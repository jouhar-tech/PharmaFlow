using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PharmaFlow.Data;
using PharmaFlow.Filters;
using PharmaFlow.Models;
using PharmaFlow.Models.ViewModels;
using PharmaFlow.Services;

namespace PharmaFlow.Controllers;

[SessionAuthorize]
public sealed class InvoiceCaptureController : Controller
{
    private const int MaxParsedItems = 200;
    private const int MaxInvoicePages = 20;

    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<InvoiceCaptureController> _logger;
    private readonly IInvoiceVisionService _invoiceVisionService;
    private readonly ISupabaseStorageService _storageService;

    public InvoiceCaptureController(
        ApplicationDbContext dbContext,
        ILogger<InvoiceCaptureController> logger,
        IInvoiceVisionService invoiceVisionService,
        ISupabaseStorageService storageService)
    {
        _dbContext = dbContext;
        _logger = logger;
        _invoiceVisionService = invoiceVisionService;
        _storageService = storageService;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Parse(
        [FromBody] InvoiceParseRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return Unauthorized();

        if (request is null)
            return BadRequest(new { message = "Invalid invoice OCR request." });

        if (string.IsNullOrWhiteSpace(request.OcrText) || request.OcrText.Length > 200_000)
            return BadRequest(new { message = "OCR text is missing or too large." });

        var inputLines = request.Lines ?? [];
        var inputWords = request.Words ?? [];

        if (inputLines.Count > 2_000)
            return BadRequest(new { message = "Too many OCR lines were supplied." });

        if (inputWords.Count > 15_000)
            return BadRequest(new { message = "Too many OCR word coordinates were supplied." });

        var sourceType = request.SourceType.Trim().ToLowerInvariant();
        if (sourceType is not ("camera" or "upload" or "pdf"))
            sourceType = "upload";

        var originalFileName = Path.GetFileName(request.OriginalFileName?.Trim() ?? "invoice");
        if (string.IsNullOrWhiteSpace(originalFileName))
            originalFileName = "invoice";

        if (originalFileName.Length > 255)
            originalFileName = originalFileName[..255];

        var lines = inputLines
            .Where(line => !string.IsNullOrWhiteSpace(line.Text))
            .Take(2_000)
            .ToList();

        if (lines.Count == 0)
        {
            lines =
            [
                new InvoiceOcrLineInput
                {
                    Text = request.OcrText,
                    Confidence = request.OcrConfidence
                }
            ];
        }

        var parsedItems = inputWords.Count > 0
            ? InvoiceOcrParser.Parse(lines, inputWords)
            : InvoiceOcrParser.Parse(lines);

        if (parsedItems.Count == 0)
            return BadRequest(new
            {
                message = "No possible stock rows were detected. Please retake the invoice with the full table visible and sharper text."
            });

        var now = DateTime.UtcNow;

        // Remove abandoned drafts and their private Storage objects after 24 hours.
        await CleanupExpiredDraftsAsync(profileId, now.AddHours(-24), cancellationToken);

        var import = new InvoiceImport
        {
            ProfileId = profileId,
            OriginalFileName = originalFileName,
            SourceType = sourceType,
            RawOcrText = request.OcrText.Trim(),
            OcrConfidence = Math.Clamp(request.OcrConfidence, 0m, 100m),
            Status = "draft",
            CreatedAt = now,
            UpdatedAt = now
        };

        foreach (var item in parsedItems.Take(MaxParsedItems))
        {
            var validation = ValidateParsedItem(item);

            import.Items.Add(new InvoiceImportItem
            {
                RowNumber = import.Items.Count + 1,
                RawLine = item.RawLine,
                ProductName = item.ProductName,
                BatchNumber = item.BatchNumber,
                ExpiryDate = item.ExpiryDate,
                Quantity = item.Quantity,
                Confidence = Math.Clamp(item.Confidence, 0m, 100m),
                ValidationStatus = validation.IsValid ? "ready" : "needs_review",
                ValidationMessage = validation.Message,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        if (import.Items.Count == 0)
            return BadRequest(new { message = "No invoice rows could be prepared." });

        _dbContext.InvoiceImports.Add(import);
        await _dbContext.SaveChangesAsync(cancellationToken);

        return Ok(new
        {
            success = true,
            importId = import.ImportId,
            redirectUrl = Url.Action(nameof(Review), "InvoiceCapture", new { id = import.ImportId })
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(26_214_400)]
    public async Task<IActionResult> ParseWithVision(
        IFormFile? invoice,
        string? originalFileName,
        string? sourceType,
        long? appendToImportId,
        CancellationToken cancellationToken)
    {
        // Starts after ASP.NET has bound the multipart form. Browser-side round-trip
        // timing separately includes the actual network upload from the device.
        var requestStopwatch = Stopwatch.StartNew();
        long imageBufferMs = 0;
        long geminiPipelineMs = 0;
        long draftCleanupMs = 0;
        long databaseInsertMs = 0;
        long storageUploadMs = 0;
        long storageMetadataSaveMs = 0;

        if (!TryGetProfileId(out var profileId))
            return Unauthorized();

        if (invoice is null || invoice.Length <= 0)
            return BadRequest(new { message = "Please select an invoice image or PDF." });

        const long maxFileBytes = 25L * 1024 * 1024;
        if (invoice.Length > maxFileBytes)
            return BadRequest(new { message = "The invoice file is too large. Please use a file smaller than 25 MB." });

        var extension = Path.GetExtension(invoice.FileName).ToLowerInvariant();
        var mimeType = invoice.ContentType?.Trim().ToLowerInvariant();

        var allowed = extension switch
        {
            ".jpg" or ".jpeg" => mimeType is "image/jpeg" or "" || mimeType?.StartsWith("image/") == true,
            ".png" => mimeType is "image/png" or "" || mimeType?.StartsWith("image/") == true,
            ".webp" => mimeType is "image/webp" or "" || mimeType?.StartsWith("image/") == true,
            ".pdf" => mimeType is "application/pdf" or "" || mimeType == "application/octet-stream",
            _ => false
        };

        if (!allowed)
            return BadRequest(new { message = "Unsupported invoice format. Use JPG, PNG, WEBP or PDF." });

        mimeType = extension == ".pdf"
            ? "application/pdf"
            : extension is ".jpg" or ".jpeg"
                ? "image/jpeg"
                : extension == ".webp"
                    ? "image/webp"
                    : "image/png";

        try
        {
            // Keep one bounded copy so the exact file sent to OCR can also be persisted
            // after Gemini succeeds. The request is already limited to 25 MB above.
            await using var bufferedInvoice = new MemoryStream((int)invoice.Length);
            var imageBufferStopwatch = Stopwatch.StartNew();
            await invoice.CopyToAsync(bufferedInvoice, cancellationToken);
            imageBufferStopwatch.Stop();
            imageBufferMs = imageBufferStopwatch.ElapsedMilliseconds;
            bufferedInvoice.Position = 0;

            var geminiStopwatch = Stopwatch.StartNew();
            var visionResult = await _invoiceVisionService.ExtractAsync(
                bufferedInvoice,
                mimeType,
                cancellationToken);
            geminiStopwatch.Stop();
            geminiPipelineMs = geminiStopwatch.ElapsedMilliseconds;

            var detectedInvoiceNumber = CleanMetadata(visionResult.InvoiceNumber, 100);
            var detectedDistributorName = CleanMetadata(visionResult.DistributorName, 200);
            var detectedInvoiceDate = TryParseInvoiceDate(visionResult.InvoiceDateText, out var parsedInvoiceDate)
                ? parsedInvoiceDate
                : (DateOnly?)null;
            var contentSha256 = Convert.ToHexString(SHA256.HashData(bufferedInvoice.ToArray()));

            InvoiceImport? existingImport = null;
            var appendingToDraft = appendToImportId.GetValueOrDefault() > 0;
            if (appendingToDraft)
            {
                existingImport = await _dbContext.InvoiceImports
                    .Include(item => item.Items)
                    .Include(item => item.Pages)
                    .FirstOrDefaultAsync(
                        item => item.ImportId == appendToImportId!.Value &&
                                item.ProfileId == profileId,
                        cancellationToken);

                if (existingImport is null)
                {
                    return NotFound(new
                    {
                        message = "The invoice draft was not found. Return to Pending Invoices and open the draft again."
                    });
                }

                if (!string.Equals(existingImport.Status, "draft", StringComparison.OrdinalIgnoreCase))
                {
                    return Conflict(new
                    {
                        message = "This invoice has already been saved. Additional pages cannot be added."
                    });
                }

                var pageAlreadyAdded = await _dbContext.InvoiceImportPages
                    .AsNoTracking()
                    .AnyAsync(
                        page => page.ImportId == existingImport.ImportId &&
                                page.ContentSha256 == contentSha256,
                        cancellationToken);

                if (pageAlreadyAdded)
                {
                    return Conflict(new
                    {
                        message = "This exact scan page is already attached to this invoice. It was not added again."
                    });
                }

                var currentPageCount = existingImport.Pages.Count;
                if (currentPageCount == 0 && !string.IsNullOrWhiteSpace(existingImport.StoragePath))
                    currentPageCount = 1;

                if (currentPageCount >= MaxInvoicePages)
                {
                    return BadRequest(new
                    {
                        message = $"An invoice can contain up to {MaxInvoicePages} captured pages."
                    });
                }

                if (!string.IsNullOrWhiteSpace(existingImport.InvoiceNumber) &&
                    !string.IsNullOrWhiteSpace(detectedInvoiceNumber) &&
                    !string.Equals(
                        NormalizeKey(existingImport.InvoiceNumber),
                        NormalizeKey(detectedInvoiceNumber),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return Conflict(new
                    {
                        message = "The detected invoice number does not match the invoice already being reviewed. Do not attach a page from another invoice."
                    });
                }

                if (!string.IsNullOrWhiteSpace(existingImport.DistributorName) &&
                    !string.IsNullOrWhiteSpace(detectedDistributorName) &&
                    !string.Equals(
                        NormalizeKey(existingImport.DistributorName),
                        NormalizeKey(detectedDistributorName),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return Conflict(new
                    {
                        message = "The detected supplier does not match the invoice already being reviewed. Do not attach a page from another supplier."
                    });
                }

                if (existingImport.InvoiceDate.HasValue &&
                    detectedInvoiceDate.HasValue &&
                    existingImport.InvoiceDate.Value != detectedInvoiceDate.Value)
                {
                    return Conflict(new
                    {
                        message = "The detected invoice date does not match the invoice already being reviewed. Check that this page belongs to the same supplier invoice."
                    });
                }
            }
            else if (!string.IsNullOrWhiteSpace(detectedInvoiceNumber))
            {
                var duplicateCheck = await CheckExistingInvoiceConflictAsync(
                    profileId,
                    detectedInvoiceNumber,
                    detectedDistributorName,
                    detectedInvoiceDate,
                    excludingImportId: null,
                    cancellationToken);

                if (duplicateCheck.IsExactDuplicate)
                {
                    return Conflict(new
                    {
                        message = duplicateCheck.Message ??
                                  $"This invoice number '{detectedInvoiceNumber}' from the same supplier and date has already been saved."
                    });
                }
            }

            var items = visionResult.Items;

            if (items.Count == 0)
                return BadRequest(new
                {
                    message = "The AI could not detect any stock rows. Make sure the full invoice table is visible and readable."
                });

            var now = DateTime.UtcNow;

            var draftCleanupStopwatch = Stopwatch.StartNew();
            await CleanupExpiredDraftsAsync(
                profileId,
                now.AddHours(-24),
                cancellationToken);
            draftCleanupStopwatch.Stop();
            draftCleanupMs = draftCleanupStopwatch.ElapsedMilliseconds;

            var safeFileName = Path.GetFileName(
                string.IsNullOrWhiteSpace(originalFileName)
                    ? invoice.FileName
                    : originalFileName.Trim());

            if (string.IsNullOrWhiteSpace(safeFileName))
                safeFileName = "invoice";

            if (safeFileName.Length > 255)
                safeFileName = safeFileName[..255];

            var normalizedSource = string.Equals(
                mimeType,
                "application/pdf",
                StringComparison.OrdinalIgnoreCase)
                ? "pdf"
                : (sourceType?.Trim().ToLowerInvariant() == "camera" ? "camera" : "upload");

            var isNewImport = existingImport is null;
            var import = existingImport ?? new InvoiceImport
            {
                ProfileId = profileId,
                OriginalFileName = safeFileName,
                SourceType = normalizedSource,
                RawOcrText = null,
                DistributorName = detectedDistributorName,
                InvoiceNumber = detectedInvoiceNumber,
                InvoiceDate = detectedInvoiceDate,
                TotalAmount = visionResult.TotalAmount > 0m
                    ? Math.Round(Math.Min(visionResult.TotalAmount, 999_999_999_999m), 2)
                    : null,
                OcrConfidence = 0m,
                Status = "draft",
                CreatedAt = now,
                UpdatedAt = now
            };

            if (isNewImport)
                _dbContext.InvoiceImports.Add(import);

            var previousItemCount = import.Items.Count;
            if (previousItemCount + items.Count > MaxParsedItems)
            {
                return BadRequest(new
                {
                    message = $"An invoice can contain up to {MaxParsedItems} product rows across all pages. This page would exceed that limit."
                });
            }

            var nextRowNumber = previousItemCount == 0
                ? 1
                : import.Items.Max(item => item.RowNumber) + 1;
            var newItems = new List<InvoiceImportItem>();
            var incomingConfidenceTotal = 0m;            foreach (var item in items.Take(MaxParsedItems))
            {
                var hasProduct = !string.IsNullOrWhiteSpace(item.ProductName);
                var hasBatch = !string.IsNullOrWhiteSpace(item.BatchNumber);
                var hasExpiry = TryParseVisionExpiry(item.ExpiryDateText, out var expiry);
                var hasQuantity = item.Quantity > 0m;
                var hasPurchasePrice = item.PurchaseUnitPrice > 0m;
                var hasMrp = item.Mrp > 0m;

                var valid = hasProduct && hasBatch && hasExpiry && hasQuantity &&
                            hasPurchasePrice && hasMrp;

                var validationMessage = !hasPurchasePrice
                    ? "Final purchase cost could not be calculated. Verify NETAMT or the GST percentages and enter the tax-inclusive purchase price."
                    : !hasMrp
                        ? "MRP could not be read confidently. Enter the invoice MRP before saving."
                        : $"Purchase price calculated including GST ({item.PurchasePriceBasis}). Verify the row before saving stock.";

                var invoiceItem = new InvoiceImportItem
                {
                    RowNumber = nextRowNumber++,
                    RawLine = BuildVisionRawLine(item),
                    ProductName = item.ProductName,
                    BatchNumber = item.BatchNumber,
                    ExpiryDate = hasExpiry ? expiry : null,
                    Quantity = hasQuantity ? item.Quantity : null,
                    PurchaseUnitPrice = hasPurchasePrice
                        ? Math.Round(Math.Min(item.PurchaseUnitPrice, 999_999_999m), 2, MidpointRounding.AwayFromZero)
                        : null,
                    Mrp = hasMrp ? Math.Round(Math.Min(item.Mrp, 999_999_999m), 2, MidpointRounding.AwayFromZero) : null,
                    Confidence = Math.Clamp(item.Confidence, 0m, 100m),
                    ValidationStatus = valid ? "ready" : "needs_review",
                    ValidationMessage = validationMessage,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                import.Items.Add(invoiceItem);
                newItems.Add(invoiceItem);
                incomingConfidenceTotal += invoiceItem.Confidence;
            }

            if (newItems.Count == 0)
                return BadRequest(new { message = "The AI returned no usable invoice rows." });

            var totalItemCount = previousItemCount + newItems.Count;
            var previousOcrConfidence = import.OcrConfidence;
            import.OcrConfidence = totalItemCount == 0
                ? 0m
                : ((import.OcrConfidence * previousItemCount) + incomingConfidenceTotal) / totalItemCount;

            var pageNumber = import.Pages.Count > 0
                ? import.Pages.Max(page => page.PageNumber) + 1
                : (!string.IsNullOrWhiteSpace(import.StoragePath) ? 2 : 1);

            var databaseInsertStopwatch = Stopwatch.StartNew();
            await _dbContext.SaveChangesAsync(cancellationToken);
            databaseInsertStopwatch.Stop();
            databaseInsertMs = databaseInsertStopwatch.ElapsedMilliseconds;

            // Each captured page is retained privately and linked to one invoice draft.
            var storagePath = $"profile-{profileId}/invoice-{import.ImportId}/page-{pageNumber}-{Guid.NewGuid():N}{extension}";
            var pageRecord = (InvoiceImportPage?)null;
            var previousStoragePath = import.StoragePath;
            var previousStorageContentType = import.StorageContentType;
            var previousDistributorName = import.DistributorName;
            var previousInvoiceNumber = import.InvoiceNumber;
            var previousInvoiceDate = import.InvoiceDate;
            var previousTotalAmount = import.TotalAmount;
            var previousUpdatedAt = import.UpdatedAt;

            try
            {
                bufferedInvoice.Position = 0;
                var storageUploadStopwatch = Stopwatch.StartNew();
                try
                {
                    await _storageService.UploadAsync(
                        storagePath,
                        bufferedInvoice,
                        mimeType,
                        cancellationToken);
                }
                finally
                {
                    storageUploadStopwatch.Stop();
                    storageUploadMs = storageUploadStopwatch.ElapsedMilliseconds;
                }

                pageRecord = new InvoiceImportPage
                {
                    ImportId = import.ImportId,
                    PageNumber = pageNumber,
                    OriginalFileName = safeFileName,
                    StoragePath = storagePath,
                    StorageContentType = mimeType,
                    ContentSha256 = contentSha256,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _dbContext.InvoiceImportPages.Add(pageRecord);
                import.Pages.Add(pageRecord);

                if (string.IsNullOrWhiteSpace(import.StoragePath))
                {
                    import.StoragePath = storagePath;
                    import.StorageContentType = mimeType;
                }

                if (string.IsNullOrWhiteSpace(import.DistributorName) && !string.IsNullOrWhiteSpace(detectedDistributorName))
                    import.DistributorName = detectedDistributorName;
                if (string.IsNullOrWhiteSpace(import.InvoiceNumber) && !string.IsNullOrWhiteSpace(detectedInvoiceNumber))
                    import.InvoiceNumber = detectedInvoiceNumber;
                if (!import.InvoiceDate.HasValue && detectedInvoiceDate.HasValue)
                    import.InvoiceDate = detectedInvoiceDate;
                // A continuation page may contain the final invoice grand total.
                // Keep the latest non-zero amount detected; the pharmacist verifies it before saving.
                if (visionResult.TotalAmount > 0m)
                    import.TotalAmount = Math.Round(Math.Min(visionResult.TotalAmount, 999_999_999_999m), 2);

                import.UpdatedAt = DateTime.UtcNow;
                var storageMetadataSaveStopwatch = Stopwatch.StartNew();
                await _dbContext.SaveChangesAsync(cancellationToken);
                storageMetadataSaveStopwatch.Stop();
                storageMetadataSaveMs = storageMetadataSaveStopwatch.ElapsedMilliseconds;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await _storageService.DeleteAsync(storagePath, CancellationToken.None);
                }
                catch (Exception cleanupException)
                {
                    _logger.LogWarning(
                        cleanupException,
                        "Could not clean up cancelled invoice page upload for import {ImportId}.",
                        import.ImportId);
                }

                if (pageRecord is not null)
                {
                    _dbContext.Entry(pageRecord).State = EntityState.Detached;
                    import.Pages.Remove(pageRecord);
                }

                if (isNewImport)
                {
                    _dbContext.InvoiceImports.Remove(import);
                }
                else
                {
                    _dbContext.InvoiceImportItems.RemoveRange(newItems);
                    import.StoragePath = previousStoragePath;
                    import.StorageContentType = previousStorageContentType;
                    import.DistributorName = previousDistributorName;
                    import.InvoiceNumber = previousInvoiceNumber;
                    import.InvoiceDate = previousInvoiceDate;
                    import.TotalAmount = previousTotalAmount;
                    import.UpdatedAt = previousUpdatedAt;
                    import.OcrConfidence = previousOcrConfidence;
                }

                try
                {
                    await _dbContext.SaveChangesAsync(CancellationToken.None);
                }
                catch (Exception cleanupException)
                {
                    _logger.LogError(
                        cleanupException,
                        "Could not clean up cancelled invoice page data for import {ImportId}.",
                        import.ImportId);
                }

                throw;
            }
            catch (Exception storageException)
            {
                requestStopwatch.Stop();
                var failedServerTotalMs = requestStopwatch.ElapsedMilliseconds;
                Response.Headers["Server-Timing"] = string.Join(", ", new[]
                {
                    $"image-buffer;dur={imageBufferMs.ToString(CultureInfo.InvariantCulture)}",
                    $"gemini-pipeline;dur={geminiPipelineMs.ToString(CultureInfo.InvariantCulture)}",
                    $"draft-cleanup;dur={draftCleanupMs.ToString(CultureInfo.InvariantCulture)}",
                    $"database-insert;dur={databaseInsertMs.ToString(CultureInfo.InvariantCulture)}",
                    $"storage-upload;dur={storageUploadMs.ToString(CultureInfo.InvariantCulture)}",
                    $"server-total;dur={failedServerTotalMs.ToString(CultureInfo.InvariantCulture)}"
                });

                _logger.LogError(
                    storageException,
                    "Invoice scan failed while storing original file. ProfileId {ProfileId}; ImportId {ImportId}; FileBytes {FileBytes}; MimeType {MimeType}; ExtractedRows {ExtractedRows}; ImageBufferMs {ImageBufferMs}; GeminiPipelineMs {GeminiPipelineMs}; DraftCleanupMs {DraftCleanupMs}; DatabaseInsertMs {DatabaseInsertMs}; StorageUploadMs {StorageUploadMs}; FailedServerTotalMs {ServerTotalMs}.",
                    profileId,
                    import.ImportId,
                    invoice.Length,
                    mimeType,
                    import.Items.Count,
                    imageBufferMs,
                    geminiPipelineMs,
                    draftCleanupMs,
                    databaseInsertMs,
                    storageUploadMs,
                    failedServerTotalMs);

                try
                {
                    await _storageService.DeleteAsync(storagePath, CancellationToken.None);
                }
                catch (Exception cleanupException)
                {
                    _logger.LogWarning(
                        cleanupException,
                        "Could not clean up invoice storage object after a failed save for import {ImportId}.",
                        import.ImportId);
                }

                if (pageRecord is not null)
                {
                    _dbContext.Entry(pageRecord).State = EntityState.Detached;
                    import.Pages.Remove(pageRecord);
                }

                if (isNewImport)
                {
                    _dbContext.InvoiceImports.Remove(import);
                }
                else
                {
                    _dbContext.InvoiceImportItems.RemoveRange(newItems);
                    import.StoragePath = previousStoragePath;
                    import.StorageContentType = previousStorageContentType;
                    import.DistributorName = previousDistributorName;
                    import.InvoiceNumber = previousInvoiceNumber;
                    import.InvoiceDate = previousInvoiceDate;
                    import.TotalAmount = previousTotalAmount;
                    import.UpdatedAt = previousUpdatedAt;
                    import.OcrConfidence = previousOcrConfidence;
                }

                try
                {
                    await _dbContext.SaveChangesAsync(CancellationToken.None);
                }
                catch (Exception cleanupException)
                {
                    _logger.LogError(
                        cleanupException,
                        "Could not clean up failed invoice page data for import {ImportId}.",
                        import.ImportId);
                }

                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    message = "The invoice page was analyzed, but its original scan could not be stored securely. No stock changes were saved for this page. Please retry."
                });
            }

            requestStopwatch.Stop();
            var totalServerMs = requestStopwatch.ElapsedMilliseconds;

            // Exposes stage timings to same-origin browser diagnostics without
            // returning invoice content, extracted medicine details or user data.
            Response.Headers["Server-Timing"] = string.Join(", ", new[]
            {
                $"image-buffer;dur={imageBufferMs.ToString(CultureInfo.InvariantCulture)}",
                $"gemini-pipeline;dur={geminiPipelineMs.ToString(CultureInfo.InvariantCulture)}",
                $"draft-cleanup;dur={draftCleanupMs.ToString(CultureInfo.InvariantCulture)}",
                $"database-insert;dur={databaseInsertMs.ToString(CultureInfo.InvariantCulture)}",
                $"storage-upload;dur={storageUploadMs.ToString(CultureInfo.InvariantCulture)}",
                $"storage-metadata-save;dur={storageMetadataSaveMs.ToString(CultureInfo.InvariantCulture)}",
                $"server-total;dur={totalServerMs.ToString(CultureInfo.InvariantCulture)}"
            });

            _logger.LogInformation(
                "Invoice scan baseline. ProfileId {ProfileId}; ImportId {ImportId}; FileBytes {FileBytes}; MimeType {MimeType}; ExtractedRows {ExtractedRows}; ImageBufferMs {ImageBufferMs}; GeminiPipelineMs {GeminiPipelineMs}; DraftCleanupMs {DraftCleanupMs}; DatabaseInsertMs {DatabaseInsertMs}; StorageUploadMs {StorageUploadMs}; StorageMetadataSaveMs {StorageMetadataSaveMs}; ServerTotalMs {ServerTotalMs}. See GeminiInvoiceVisionService logs for model, fallback and Gemini API duration.",
                profileId,
                import.ImportId,
                invoice.Length,
                mimeType,
                import.Items.Count,
                imageBufferMs,
                geminiPipelineMs,
                draftCleanupMs,
                databaseInsertMs,
                storageUploadMs,
                storageMetadataSaveMs,
                totalServerMs);

            return Ok(new
            {
                success = true,
                importId = import.ImportId,
                redirectUrl = Url.Action(nameof(Review), "InvoiceCapture", new { id = import.ImportId })
            });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Gemini invoice extraction could not be completed for profile {ProfileId}.", profileId);
            return BadRequest(new { message = ex.Message });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status408RequestTimeout, new
            {
                message = "Invoice analysis was canceled. Please try again."
            });
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(
                ex,
                "Gemini invoice analysis timed out for profile {ProfileId}.",
                profileId);

            return StatusCode(StatusCodes.Status504GatewayTimeout, new
            {
                message = "Gemini is taking too long to analyze this invoice. Please retry. If it happens again, try a smaller, clearer invoice image or PDF."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected Gemini invoice extraction error for profile {ProfileId}.", profileId);
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                message = "The invoice could not be analyzed right now. Please try again."
            });
        }
    }

    private async Task<InvoiceDuplicateCheck> CheckExistingInvoiceConflictAsync(
        long profileId,
        string invoiceNumber,
        string? distributorName,
        DateOnly? invoiceDate,
        long? excludingImportId,
        CancellationToken cancellationToken)
    {
        var normalizedInvoiceNumber = NormalizeKey(invoiceNumber);
        if (normalizedInvoiceNumber.Length == 0)
            return new InvoiceDuplicateCheck(false, null, null);

        var query = _dbContext.InvoiceImports
            .AsNoTracking()
            .Where(existing =>
                existing.ProfileId == profileId &&
                (existing.Status == "saved" || existing.Status == "draft") &&
                existing.InvoiceNumber != null &&
                existing.InvoiceNumber.Trim().ToUpper() == normalizedInvoiceNumber);

        if (excludingImportId.HasValue)
            query = query.Where(existing => existing.ImportId != excludingImportId.Value);

        var candidates = await query
            .Select(existing => new
            {
                existing.Status,
                existing.DistributorName,
                existing.InvoiceDate
            })
            .ToListAsync(cancellationToken);

        var normalizedSupplier = NormalizeKey(distributorName);
        string? reviewWarning = null;

        foreach (var candidate in candidates)
        {
            var savedSupplier = NormalizeKey(candidate.DistributorName);

            // A supplier can reuse the same invoice number as another supplier.
            // When both supplier names are known and differ, this is not a duplicate.
            if (!string.IsNullOrWhiteSpace(normalizedSupplier) &&
                !string.IsNullOrWhiteSpace(savedSupplier) &&
                !string.Equals(normalizedSupplier, savedSupplier, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sameSupplierKnown =
                !string.IsNullOrWhiteSpace(normalizedSupplier) &&
                !string.IsNullOrWhiteSpace(savedSupplier);

            var sameDateKnown =
                invoiceDate.HasValue &&
                candidate.InvoiceDate.HasValue &&
                invoiceDate.Value == candidate.InvoiceDate.Value;

            if (sameSupplierKnown && sameDateKnown)
            {
                var duplicateMessage = string.Equals(
                    candidate.Status,
                    "draft",
                    StringComparison.OrdinalIgnoreCase)
                    ? "Duplicate invoice draft detected. An unsaved invoice from this supplier with the same invoice number and date already exists. Open Pending Invoices and use Add another page instead of starting a second invoice."
                    : "This invoice number from the same supplier and invoice date has already been saved. Saving it again could duplicate stock.";

                return new InvoiceDuplicateCheck(true, duplicateMessage, null);
            }

            reviewWarning = sameSupplierKnown
                ? "A saved invoice from this supplier uses the same invoice number but has a different or missing invoice date. Verify that this is a separate invoice before saving."
                : "A saved invoice uses this invoice number, but the supplier or date could not be compared confidently. Verify the invoice details before saving.";
        }

        return new InvoiceDuplicateCheck(false, null, reviewWarning);
    }

    private static string BuildVisionRawLine(InvoiceVisionItem item) =>
        string.Join(
            " | ",
            new[]
            {
                item.ProductName,
                item.BatchNumber,
                item.ExpiryDateText,
                item.Quantity > 0m
                    ? $"Qty={item.Quantity.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty,
                item.BaseUnitRate > 0m
                    ? $"Rate={item.BaseUnitRate.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty,
                item.NetLineAmount > 0m
                    ? $"NetAmount={item.NetLineAmount.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty,
                item.CgstPercent > 0m
                    ? $"CGST={item.CgstPercent.ToString(CultureInfo.InvariantCulture)}%"
                    : string.Empty,
                item.SgstPercent > 0m
                    ? $"SGST={item.SgstPercent.ToString(CultureInfo.InvariantCulture)}%"
                    : string.Empty,
                item.IgstPercent > 0m
                    ? $"IGST={item.IgstPercent.ToString(CultureInfo.InvariantCulture)}%"
                    : string.Empty,
                item.GstPercent > 0m
                    ? $"GST={item.GstPercent.ToString(CultureInfo.InvariantCulture)}%"
                    : string.Empty,
                item.PurchaseUnitPrice > 0m
                    ? $"PurchasePriceInclTax={item.PurchaseUnitPrice.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty,
                item.PurchasePriceBasis,
                item.Mrp > 0m
                    ? $"MRP={item.Mrp.ToString(CultureInfo.InvariantCulture)}"
                    : string.Empty
            }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static DateOnly GetIndiaToday() =>
        DateOnly.FromDateTime(
            DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime);

    private static string? CleanMetadata(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var normalized = Regex.Replace(value.Trim(), @"\s+", " ");
        return normalized.Length <= maxLength
            ? normalized
            : normalized[..maxLength].Trim();
    }

    private static bool TryParseInvoiceDate(string? value, out DateOnly date)
    {
        date = default;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var text = value.Trim();

        var formats = new[]
        {
            "yyyy-MM-dd",
            "dd-MM-yyyy",
            "dd/MM/yyyy",
            "dd.MM.yyyy",
            "MM-dd-yyyy",
            "MM/dd/yyyy",
            "yyyy/MM/dd"
        };

        return DateOnly.TryParseExact(
                   text,
                   formats,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.None,
                   out date)
               || DateOnly.TryParse(
                   text,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AllowWhiteSpaces,
                   out date);
    }

    private static bool TryParseVisionExpiry(string? value, out DateOnly date)
    {
        date = default;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var text = value.Trim();

        if (DateOnly.TryParseExact(
                text,
                new[] { "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "dd.MM.yyyy", "MM-yyyy", "MM/yyyy", "MM.yy", "MM-yy", "MM/yy" },
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out date))
        {
            if (Regex.IsMatch(text, @"^\d{2}([./-])?\d{2}$"))
            {
                var parts = Regex.Split(text, @"[./-]").Where(part => !string.IsNullOrWhiteSpace(part)).ToArray();
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], out var month) &&
                    int.TryParse(parts[1], out var year))
                {
                    year = year < 100 ? 2000 + year : year;
                    if (month is >= 1 and <= 12)
                    {
                        date = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
                        return true;
                    }
                }
            }

            return true;
        }

        if (DateOnly.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out date))
        {
            return true;
        }

        return false;
    }

    [HttpGet]
    public async Task<IActionResult> BatchReview(
        string? ids,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return RedirectToAction("Login", "Account");

        var parsedIds = (ids ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => long.TryParse(value, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .Take(20)
            .ToList();

        var query = _dbContext.InvoiceImports
            .AsNoTracking()
            .Where(item =>
                item.ProfileId == profileId &&
                item.Status.ToLower() == "draft");

        if (parsedIds.Count > 0)
            query = query.Where(item => parsedIds.Contains(item.ImportId));

        var imports = await query
            .OrderByDescending(item => item.UpdatedAt)
            .Select(item => new InvoiceBatchReviewItemViewModel
            {
                ImportId = item.ImportId,
                InvoiceNumber = 0,
                SupplierInvoiceNumber = item.InvoiceNumber,
                DistributorName = item.DistributorName,
                InvoiceDate = item.InvoiceDate,
                OriginalFileName = item.OriginalFileName,
                SourceType = item.SourceType,
                OcrConfidence = item.OcrConfidence,
                ItemCount = item.Items.Count,
                PageCount = item.Pages.Count > 0
                    ? item.Pages.Count
                    : (!string.IsNullOrWhiteSpace(item.StoragePath) ? 1 : 0),
                Status = item.Status
            })
            .ToListAsync(cancellationToken);

        if (parsedIds.Count > 0)
            imports = imports.OrderBy(item => parsedIds.IndexOf(item.ImportId)).ToList();

        imports = imports
            .Select((item, index) =>
            {
                item.InvoiceNumber = index + 1;
                return item;
            })
            .ToList();

        ViewData["Title"] = "Pending Supplier Invoices";
        return View(new InvoiceBatchReviewViewModel
        {
            Invoices = imports
        });
    }

    [HttpGet]
    public async Task<IActionResult> Review(
        long id,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return RedirectToAction("Login", "Account");

        var import = await _dbContext.InvoiceImports
            .AsNoTracking()
            .Include(item => item.Items.OrderBy(row => row.RowNumber))
            .Include(item => item.Pages.OrderBy(page => page.PageNumber))
            .FirstOrDefaultAsync(
                item => item.ImportId == id && item.ProfileId == profileId,
                cancellationToken);

        if (import is null)
            return NotFound();

        var model = await BuildReviewModelAsync(import, cancellationToken);
        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(long id, CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return Unauthorized();

        var import = await _dbContext.InvoiceImports
            .Include(item => item.Pages)
            .FirstOrDefaultAsync(
                item => item.ImportId == id && item.ProfileId == profileId,
                cancellationToken);

        if (import is null)
            return NotFound();

        if (!string.Equals(import.Status, "draft", StringComparison.OrdinalIgnoreCase))
        {
            TempData["InvoiceActionError"] =
                "Only unsaved supplier invoice drafts can be cancelled. Saved stock was not changed.";
            return RedirectToAction(nameof(Review), new { id = import.ImportId });
        }

        var storagePaths = import.Pages
            .Select(page => page.StoragePath)
            .Append(import.StoragePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        try
        {
            foreach (var storagePath in storagePaths)
                await _storageService.DeleteAsync(storagePath!, cancellationToken);
        }
        catch (Exception storageException)
        {
            _logger.LogError(
                storageException,
                "Could not delete all stored pages for cancelled invoice draft {ImportId}.",
                import.ImportId);
            TempData["InvoiceActionError"] =
                "One or more scanned invoice pages could not be deleted. The draft was kept; please try cancelling again.";
            return RedirectToAction(nameof(Review), new { id = import.ImportId });
        }

        try
        {
            // InvoiceImport.Items are configured with cascade delete. Removing this
            // draft deletes its extracted rows too; inventory batches are untouched.
            _dbContext.InvoiceImports.Remove(import);
            await _dbContext.SaveChangesAsync(cancellationToken);

            TempData["InvoiceActionMessage"] =
                "The scanned supplier invoice was cancelled and deleted. No stock was changed.";
            return RedirectToAction(nameof(BatchReview));
        }
        catch (Exception deleteException)
        {
            _logger.LogError(
                deleteException,
                "Could not delete invoice draft {ImportId} for profile {ProfileId}.",
                import.ImportId,
                profileId);
            TempData["InvoiceActionError"] =
                "The invoice draft could not be deleted. Please refresh and try again.";
            return RedirectToAction(nameof(BatchReview));
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(
        InvoiceReviewViewModel model,
        CancellationToken cancellationToken)
    {
        if (!TryGetProfileId(out var profileId))
            return Unauthorized();

        if (model.ImportId <= 0)
            return BadRequest(new { message = "Invalid invoice import." });

        try
        {
            return await WriteRetry.RunAsync(_dbContext,
                () => SaveOnceAsync(profileId, model, cancellationToken), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Unconfirmed invoice {ImportId} for {ProfileId}", model.ImportId, profileId);
            model.ErrorMessage = "Save could not be confirmed. Check this invoice in Purchases before retrying the same draft.";
            return View("Review", model);
        }
    }

    private async Task<IActionResult> SaveOnceAsync(long profileId, InvoiceReviewViewModel model,
        CancellationToken cancellationToken)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, cancellationToken);
        var import = await _dbContext.InvoiceImports
            .Include(item => item.Items)
            .Include(item => item.Pages)
            .FirstOrDefaultAsync(
                item => item.ImportId == model.ImportId && item.ProfileId == profileId,
                cancellationToken);
        if (import is null)
            return NotFound();

        if (!string.Equals(import.Status, "draft", StringComparison.OrdinalIgnoreCase))
        {
            return RedirectToAction(nameof(Review), new { id = import.ImportId });
        }

        model.DistributorName = CleanMetadata(model.DistributorName, 200) ?? string.Empty;
        model.InvoiceNumber = CleanMetadata(model.InvoiceNumber, 100) ?? string.Empty;

        model.PageCount = import.Pages.Count > 0
            ? import.Pages.Count
            : (!string.IsNullOrWhiteSpace(import.StoragePath) ? 1 : 0);
        model.PageFileNames = import.Pages
            .OrderBy(page => page.PageNumber)
            .Select(page => page.OriginalFileName)
            .ToList();

        if (!string.IsNullOrWhiteSpace(model.InvoiceNumber))
        {
            var duplicateCheck = await CheckExistingInvoiceConflictAsync(
                profileId,
                model.InvoiceNumber,
                model.DistributorName,
                model.InvoiceDate,
                excludingImportId: import.ImportId,
                cancellationToken);

            if (duplicateCheck.IsExactDuplicate)
            {
                model.ErrorMessage = duplicateCheck.Message;
                ModelState.AddModelError(nameof(model.InvoiceNumber), model.ErrorMessage!);
                return View("Review", model);
            }

            model.InvoiceNumberReuseWarning = duplicateCheck.ReviewWarning;
            if (!string.IsNullOrWhiteSpace(duplicateCheck.ReviewWarning) &&
                !model.ConfirmInvoiceNumberReuse)
            {
                model.InvoiceNumberReuseWarning = duplicateCheck.ReviewWarning;
                model.ErrorMessage = "Please confirm that you checked the supplier and invoice date before saving.";
                return View("Review", model);
            }
        }

        if (model.TotalAmount is < 0m or > 999_999_999_999m)
        {
            model.ErrorMessage = "Total purchased amount is invalid.";
            return View("Review", model);
        }

        import.DistributorName = string.IsNullOrWhiteSpace(model.DistributorName)
            ? null
            : model.DistributorName;
        import.InvoiceNumber = string.IsNullOrWhiteSpace(model.InvoiceNumber)
            ? null
            : model.InvoiceNumber;
        import.InvoiceDate = model.InvoiceDate;
        import.TotalAmount = model.TotalAmount is > 0m
            ? decimal.Round(model.TotalAmount.Value, 2, MidpointRounding.AwayFromZero)
            : null;

        if (!ModelState.IsValid)
        {
            model.ErrorMessage = "Please correct the highlighted fields before saving stock.";
            return View("Review", model);
        }

        var postedItems = model.Items
            .Where(item => !item.Removed)
            .ToList();

        if (postedItems.Count == 0)
        {
            model.ErrorMessage = "Add at least one valid stock row before saving.";
            return View("Review", model);
        }

        if (postedItems.Count > MaxParsedItems)
        {
            model.ErrorMessage = $"An invoice can contain up to {MaxParsedItems} stock rows per import.";
            return View("Review", model);
        }

        var postedIds = postedItems
            .Where(item => item.ImportItemId > 0)
            .Select(item => item.ImportItemId)
            .ToHashSet();

        if (postedIds.Any(id => import.Items.All(dbItem => dbItem.ImportItemId != id)))
        {
            model.ErrorMessage = "One or more invoice rows are invalid. Please refresh the review page and try again.";
            return View("Review", model);
        }

        var validationErrors = new Dictionary<long, string>();

        foreach (var item in postedItems)
        {
            var rowError = ValidateReviewItem(item);
            if (rowError is not null)
                validationErrors[item.ImportItemId] = rowError;
        }

        if (validationErrors.Count > 0)
        {
            ApplyValidationErrors(model, validationErrors);
            model.ErrorMessage = "Please correct the highlighted rows before saving stock.";
            return View("Review", model);
        }

        var existingProducts = await _dbContext.Products
            .Where(product => product.ProfileId == profileId)
            .OrderBy(product => product.ProductId)
            .ToListAsync(cancellationToken);

        var productGroups = existingProducts
            .GroupBy(product => NormalizeKey(product.ProductName))
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

        var requestedBatchKeys = postedItems
            .Select(item => NormalizeKey(item.BatchNumber))
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Batch number is a second identity key. Resolve it across this pharmacy's
        // inventory so an OCR name variation does not create a duplicate product.
        var existingBatches = requestedBatchKeys.Count == 0
            ? new List<ProductBatch>()
            : await _dbContext.ProductBatches
                .Include(batch => batch.Product)
                .Where(batch =>
                    batch.Product.ProfileId == profileId &&
                    requestedBatchKeys.Contains(batch.BatchNumber.Trim().ToUpper()))
                .ToListAsync(cancellationToken);

        var batchesByNumber = existingBatches
            .GroupBy(batch => NormalizeKey(batch.BatchNumber))
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

        var newProducts = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);
        var rowProducts = new Dictionary<InvoiceReviewItemViewModel, Product>();

        foreach (var item in postedItems)
        {
            var productKey = NormalizeKey(item.ProductName);
            var batchKey = NormalizeKey(item.BatchNumber);
            var nameMatches = productGroups.TryGetValue(productKey, out var namedProducts)
                ? namedProducts
                : new List<Product>();
            var batchMatches = batchesByNumber.TryGetValue(batchKey, out var matchedBatches)
                ? matchedBatches
                : new List<ProductBatch>();
            var batchProducts = batchMatches
                .Select(batch => batch.Product)
                .GroupBy(product => product.ProductId)
                .Select(group => group.First())
                .ToList();
            Product? nameProduct = null;

            if (nameMatches.Count == 1)
            {
                nameProduct = nameMatches[0];
            }
            else if (nameMatches.Count > 1 && batchProducts.Count == 1 &&
                     nameMatches.Any(product => product.ProductId == batchProducts[0].ProductId))
            {
                nameProduct = batchProducts[0];
            }
            else if (nameMatches.Count > 1)
            {
                validationErrors[item.ImportItemId] =
                    "Multiple inventory products have this name. Match the correct batch number or clean the duplicate product records first.";
                continue;
            }

            Product? batchProduct;
            if (batchProducts.Count > 1)
            {
                if (nameProduct is null ||
                    !batchProducts.Any(product => product.ProductId == nameProduct.ProductId))
                {
                    validationErrors[item.ImportItemId] =
                        "This batch number belongs to more than one product. The medicine name does not identify one of those products.";
                    continue;
                }

                batchProduct = nameProduct;
                batchMatches = batchMatches
                    .Where(batch => batch.ProductId == nameProduct.ProductId)
                    .ToList();
            }
            else
            {
                batchProduct = batchProducts.SingleOrDefault();
            }

            if (nameProduct is not null && batchProduct is not null &&
                nameProduct.ProductId != batchProduct.ProductId)
            {
                validationErrors[item.ImportItemId] =
                    "The product name and batch number match different inventory products. Verify this invoice row before saving.";
                continue;
            }

            Product? product = nameProduct ?? batchProduct;

            if (product is null)
            {
                if (!newProducts.TryGetValue(productKey, out product))
                {
                    product = new Product
                    {
                        ProfileId = profileId,
                        ProductName = item.ProductName.Trim(),
                        ReorderLevel = 0m,
                        IsPrescriptionRequired = false,
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    };
                    newProducts[productKey] = product;
                }
            }

            product.IsActive = true;
            rowProducts[item] = product;
        }

        if (validationErrors.Count > 0)
        {
            ApplyValidationErrors(model, validationErrors);
            model.ErrorMessage = "Some product names or batch numbers match multiple inventory records. No changes were saved.";
            return View("Review", model);
        }

        var existingProductIds = rowProducts.Values
            .Where(product => product.ProductId > 0)
            .Select(product => product.ProductId)
            .Distinct()
            .ToList();

        var batchLookup = existingBatches
            .Where(batch => existingProductIds.Contains(batch.ProductId))
            .OrderByDescending(batch => batch.UpdatedAt)
            .GroupBy(batch => BatchKey(batch.ProductId, batch.BatchNumber))
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var aggregateRows = new List<AggregatedStockRow>();
        foreach (var group in postedItems.GroupBy(
                     item =>
                     {
                         var product = rowProducts[item];
                         var productIdentity = product.ProductId > 0
                             ? product.ProductId.ToString(CultureInfo.InvariantCulture)
                             : "new:" + NormalizeKey(product.ProductName);
                         return $"{productIdentity}\u001F{NormalizeKey(item.BatchNumber)}\u001F{item.ExpiryDate!.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
                     },
                     StringComparer.OrdinalIgnoreCase))
        {
            var rows = group.ToList();
            var first = rows[0];
            var quantity = rows.Sum(row => row.Quantity.GetValueOrDefault());
            var purchaseUnitPrice = rows
                .Select(row => row.PurchaseUnitPrice)
                .FirstOrDefault(price => price is > 0m);
            var mrp = rows
                .Select(row => row.Mrp)
                .FirstOrDefault(price => price is > 0m);
            var product = rowProducts[first];
            aggregateRows.Add(new AggregatedStockRow(
                first,
                product,
                first.BatchNumber.Trim(),
                first.ExpiryDate!.Value,
                quantity,
                purchaseUnitPrice,
                mrp,
                rows));
        }

        foreach (var sameBatchRows in aggregateRows.GroupBy(
                     row => $"{(row.Product.ProductId > 0 ? row.Product.ProductId.ToString(CultureInfo.InvariantCulture) : "new:" + NormalizeKey(row.Product.ProductName))}\\u001F{NormalizeKey(row.BatchNumber)}",
                     StringComparer.OrdinalIgnoreCase))
        {
            if (sameBatchRows.Select(row => row.ExpiryDate).Distinct().Count() > 1)
            {
                foreach (var row in sameBatchRows)
                foreach (var item in row.SourceItems)
                    validationErrors[item.ImportItemId] =
                        "The same batch number has more than one expiry date in this invoice. Correct the expiry before saving.";
            }
        }

        if (validationErrors.Count > 0)
        {
            ApplyValidationErrors(model, validationErrors);
            model.ErrorMessage = "The same batch number has conflicting expiry dates. No changes were saved.";
            return View("Review", model);
        }

        foreach (var row in aggregateRows)
        {
            if (validationErrors.Count > 0)
                break;

            if (row.Quantity <= 0m || row.Quantity > 999_999_999m)
            {
                foreach (var item in row.SourceItems)
                    validationErrors[item.ImportItemId] = "The incoming stock quantity is too large or invalid.";
                continue;
            }

            if (row.Product.ProductId <= 0)
                continue;

            var key = BatchKey(row.Product.ProductId, row.BatchNumber);
            if (batchLookup.TryGetValue(key, out var existingBatch) && existingBatch.IsQuarantined)
            {
                foreach (var item in row.SourceItems)
                    validationErrors[item.ImportItemId] =
                        "This batch is quarantined and cannot receive new stock.";
            }
        }

        if (validationErrors.Count > 0)
        {
            ApplyValidationErrors(model, validationErrors);
            model.ErrorMessage = "One or more rows conflict with existing stock. No changes were saved.";
            return View("Review", model);
        }

        var claimed = await _dbContext.InvoiceImports
            .Where(x => x.ImportId == model.ImportId && x.ProfileId == profileId && x.Status == import.Status)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "saved"), cancellationToken);
        if (claimed != 1)
            return RedirectToAction(nameof(Review), new { id = import.ImportId });

        foreach (var newProduct in newProducts.Values)
            _dbContext.Products.Add(newProduct);

        await _dbContext.SaveChangesAsync(cancellationToken);

        var now = DateTime.UtcNow;
        var incomingProductIds = rowProducts.Values
            .Select(product => product.ProductId)
            .Where(productId => productId > 0)
            .Distinct()
            .ToList();

        // A new receipt is treated as movement for the medicine. Retire all
        // previous usable on-hand quantities for each product, then apply every
        // batch contained in this invoice. Old batches remain for traceability.
        var previousStockBatches = incomingProductIds.Count == 0
            ? new List<ProductBatch>()
            : await _dbContext.ProductBatches
                .Where(batch =>
                    incomingProductIds.Contains(batch.ProductId) &&
                    batch.IsActive &&
                    !batch.IsQuarantined &&
                    batch.QuantityOnHand > 0)
                .ToListAsync(cancellationToken);

        foreach (var previousBatch in previousStockBatches)
        {
            previousBatch.QuantityOnHand = 0m;
            previousBatch.UpdatedAt = now;
        }

        var newBatchLookup = new Dictionary<string, ProductBatch>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in aggregateRows)
        {
            var key = BatchKey(row.Product.ProductId, row.BatchNumber);

            if (batchLookup.TryGetValue(key, out var existingBatch))
            {
                existingBatch.BatchNumber = row.BatchNumber;
                existingBatch.ExpiryDate = row.ExpiryDate;
                existingBatch.QuantityOnHand = row.Quantity;

                if (row.PurchaseUnitPrice is > 0m)
                {
                    existingBatch.PurchaseUnitPrice = decimal.Round(
                        row.PurchaseUnitPrice.Value,
                        2,
                        MidpointRounding.AwayFromZero);
                }

                if (row.Mrp is > 0m)
                {
                    existingBatch.Mrp = decimal.Round(row.Mrp.Value, 2, MidpointRounding.AwayFromZero);
                    existingBatch.SellingUnitPrice = decimal.Round(
                        row.Mrp.Value,
                        2,
                        MidpointRounding.AwayFromZero);
                }

                existingBatch.IsActive = true;
                existingBatch.UpdatedAt = now;
                newBatchLookup[key] = existingBatch;
            }
            else
            {
                var newBatch = new ProductBatch
                {
                    ProductId = row.Product.ProductId,
                    BatchNumber = row.BatchNumber,
                    ExpiryDate = row.ExpiryDate,
                    QuantityOnHand = row.Quantity,
                    PurchaseUnitPrice = row.PurchaseUnitPrice is > 0m
                        ? decimal.Round(row.PurchaseUnitPrice.Value, 2, MidpointRounding.AwayFromZero)
                        : 0m,
                    Mrp = row.Mrp,
                    SellingUnitPrice = row.Mrp is > 0m
                        ? decimal.Round(row.Mrp.Value, 2, MidpointRounding.AwayFromZero)
                        : 0m,
                    IsQuarantined = false,
                    IsActive = true,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                _dbContext.ProductBatches.Add(newBatch);
                newBatchLookup[key] = newBatch;
            }
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        var importItemsById = import.Items
            .ToDictionary(item => item.ImportItemId);

        var nextRowNumber = import.Items.Count == 0
            ? 1
            : import.Items.Max(item => item.RowNumber) + 1;

        foreach (var item in model.Items)
        {
            if (item.Removed)
            {
                if (item.ImportItemId > 0 &&
                    importItemsById.TryGetValue(item.ImportItemId, out var removedItem))
                {
                    removedItem.ValidationStatus = "removed";
                    removedItem.ValidationMessage = "Removed during review.";
                    removedItem.UpdatedAt = DateTime.UtcNow;
                }

                continue;
            }

            var product = rowProducts[item];
            var batch = newBatchLookup[BatchKey(product.ProductId, item.BatchNumber, item.ExpiryDate!.Value)];

            InvoiceImportItem entity;
            if (item.ImportItemId > 0 && importItemsById.TryGetValue(item.ImportItemId, out var existingItem))
            {
                entity = existingItem;
            }
            else
            {
                entity = new InvoiceImportItem
                {
                    ImportId = import.ImportId,
                    RowNumber = nextRowNumber++
                };
                _dbContext.InvoiceImportItems.Add(entity);
            }

            entity.RawLine = string.IsNullOrWhiteSpace(entity.RawLine)
                ? null
                : entity.RawLine;
            entity.ProductName = item.ProductName.Trim();
            entity.BatchNumber = item.BatchNumber.Trim();
            entity.ExpiryDate = item.ExpiryDate;
            entity.Quantity = item.Quantity;
            entity.PurchaseUnitPrice = item.PurchaseUnitPrice is > 0m
                ? decimal.Round(Math.Min(item.PurchaseUnitPrice.Value, 999_999_999m), 2, MidpointRounding.AwayFromZero)
                : null;
            entity.Mrp = item.Mrp is > 0m
                ? decimal.Round(Math.Min(item.Mrp.Value, 999_999_999m), 2, MidpointRounding.AwayFromZero)
                : null;
            entity.Confidence = Math.Clamp(item.Confidence, 0m, 100m);
            entity.ValidationStatus = "saved";
            entity.ValidationMessage = "Saved to stock.";
            entity.MatchedProductId = product.ProductId;
            entity.SavedBatchId = batch.BatchId;
            entity.UpdatedAt = DateTime.UtcNow;

            if (entity.CreatedAt == default)
                entity.CreatedAt = DateTime.UtcNow;
        }

        import.Status = "saved";
        import.RawOcrText = null;
        import.ErrorMessage = null;
        import.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return RedirectToAction(nameof(Review), new { id = import.ImportId });
    }

    private async Task<InvoiceReviewViewModel> BuildReviewModelAsync(
        InvoiceImport import,
        CancellationToken cancellationToken)
    {
        var products = await _dbContext.Products
            .AsNoTracking()
            .Where(product => product.ProfileId == import.ProfileId)
            .ToListAsync(cancellationToken);

        var productMap = products
            .GroupBy(product => NormalizeKey(product.ProductName))
            .ToDictionary(
                group => group.Key,
                group => group.ToList(),
                StringComparer.OrdinalIgnoreCase);

        var requestedBatchKeys = import.Items
            .Select(item => NormalizeKey(item.BatchNumber))
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var batches = requestedBatchKeys.Count == 0
            ? new List<ProductBatch>()
            : await _dbContext.ProductBatches
                .AsNoTracking()
                .Include(batch => batch.Product)
                .Where(batch =>
                    batch.Product.ProfileId == import.ProfileId &&
                    requestedBatchKeys.Contains(batch.BatchNumber.Trim().ToUpper()))
                .ToListAsync(cancellationToken);

        var batchMap = batches
            .GroupBy(batch => NormalizeKey(batch.BatchNumber))
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(batch => batch.UpdatedAt).ToList(),
                StringComparer.OrdinalIgnoreCase);

        var isSavedImport = string.Equals(
            import.Status,
            "saved",
            StringComparison.OrdinalIgnoreCase);

        var items = import.Items
            .OrderBy(item => item.RowNumber)
            .Select(item =>
            {
                // A saved invoice is a historical record. Do not recalculate its
                // original validation as if it were an unsaved draft.
                var validation = isSavedImport
                    ? (
                        Status: item.ValidationStatus,
                        Message: item.ValidationMessage ?? "Saved to stock.",
                        ProductId: item.MatchedProductId,
                        BatchId: item.SavedBatchId)
                    : GetReviewValidation(item, productMap, batchMap);

                return new InvoiceReviewItemViewModel
                {
                    ImportItemId = item.ImportItemId,
                    RowNumber = item.RowNumber,
                    RawLine = item.RawLine ?? string.Empty,
                    ProductName = item.ProductName,
                    BatchNumber = item.BatchNumber,
                    ExpiryDate = item.ExpiryDate,
                    Quantity = item.Quantity,
                    PurchaseUnitPrice = item.PurchaseUnitPrice,
                    Confidence = item.Confidence,
                    Mrp = item.Mrp,
                    ValidationStatus = validation.Status,
                    ValidationMessage = validation.Message,
                    MatchedProductId = validation.ProductId,
                    SavedBatchId = validation.BatchId,
                    Removed = string.Equals(
                        item.ValidationStatus,
                        "removed",
                        StringComparison.OrdinalIgnoreCase)
                };
            })
            .ToList();

        var pageFileNames = import.Pages
            .OrderBy(page => page.PageNumber)
            .Select(page => page.OriginalFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();

        var pageCount = import.Pages.Count > 0
            ? import.Pages.Count
            : (!string.IsNullOrWhiteSpace(import.StoragePath) ? 1 : 0);

        var duplicateCheck = !isSavedImport && !string.IsNullOrWhiteSpace(import.InvoiceNumber)
            ? await CheckExistingInvoiceConflictAsync(
                import.ProfileId,
                import.InvoiceNumber,
                import.DistributorName,
                import.InvoiceDate,
                excludingImportId: import.ImportId,
                cancellationToken)
            : new InvoiceDuplicateCheck(false, null, null);

        return new InvoiceReviewViewModel
        {
            ImportId = import.ImportId,
            OriginalFileName = import.OriginalFileName,
            SourceType = import.SourceType,
            DistributorName = import.DistributorName ?? string.Empty,
            InvoiceNumber = import.InvoiceNumber ?? string.Empty,
            InvoiceDate = import.InvoiceDate,
            TotalAmount = import.TotalAmount,
            OcrConfidence = import.OcrConfidence,
            Status = import.Status,
            ErrorMessage = import.ErrorMessage,
            PageCount = pageCount,
            PageFileNames = pageFileNames.Count > 0
                ? pageFileNames
                : (!string.IsNullOrWhiteSpace(import.StoragePath) ? [import.OriginalFileName] : []),
            InvoiceNumberReuseWarning = duplicateCheck.ReviewWarning,
            Items = items
        };
    }

    private static (string Status, string Message, long? ProductId, long? BatchId) GetReviewValidation(
        InvoiceImportItem item,
        IReadOnlyDictionary<string, List<Product>> productMap,
        IReadOnlyDictionary<string, List<ProductBatch>> batchMap)
    {
        if (string.IsNullOrWhiteSpace(item.ProductName) ||
            string.IsNullOrWhiteSpace(item.BatchNumber) ||
            !item.ExpiryDate.HasValue ||
            item.Quantity is not > 0)
        {
            return ("needs_review", item.ValidationMessage ?? "Complete the required fields.", null, null);
        }

        if (item.PurchaseUnitPrice is not > 0m)
        {
            return ("needs_review",
                "Final tax-inclusive purchase price could not be calculated. Verify NETAMT or enter the price after applying GST.",
                null,
                null);
        }

        if (item.Mrp is not > 0m)
        {
            return ("needs_review", "MRP could not be read confidently. Enter the invoice MRP.", null, null);
        }

        var productKey = NormalizeKey(item.ProductName);
        var batchKey = NormalizeKey(item.BatchNumber);
        var nameMatches = productMap.TryGetValue(productKey, out var namedProducts)
            ? namedProducts
            : new List<Product>();
        var batchMatches = batchMap.TryGetValue(batchKey, out var matchedBatches)
            ? matchedBatches
            : new List<ProductBatch>();
        var batchProducts = batchMatches
            .Select(batch => batch.Product)
            .GroupBy(product => product.ProductId)
            .Select(group => group.First())
            .ToList();
        Product? nameProduct = null;

        if (nameMatches.Count == 1)
        {
            nameProduct = nameMatches[0];
        }
        else if (nameMatches.Count > 1 && batchProducts.Count == 1 &&
                 nameMatches.Any(candidate => candidate.ProductId == batchProducts[0].ProductId))
        {
            nameProduct = batchProducts[0];
        }
        else if (nameMatches.Count > 1)
        {
            return ("needs_review", "Multiple inventory products have this name. Verify the product or batch number.", null, null);
        }

        Product? batchProduct;
        if (batchProducts.Count > 1)
        {
            if (nameProduct is null ||
                !batchProducts.Any(candidate => candidate.ProductId == nameProduct.ProductId))
            {
                return ("needs_review", "This batch number belongs to more than one product. The medicine name does not identify one of those products.", null, null);
            }

            batchProduct = nameProduct;
            batchMatches = batchMatches.Where(batch => batch.ProductId == nameProduct.ProductId).ToList();
        }
        else
        {
            batchProduct = batchProducts.SingleOrDefault();
        }

        if (nameProduct is not null && batchProduct is not null &&
            nameProduct.ProductId != batchProduct.ProductId)
        {
            return ("needs_review", "The product name and batch number match different inventory products.", null, null);
        }

        Product? product = nameProduct ?? batchProduct;
        if (product is null)
            return ("ready", "A new product and stock batch will be created.", null, null);

        var existingBatch = batchMatches
            .Where(batch => batch.ProductId == product.ProductId)
            .OrderByDescending(batch => batch.UpdatedAt)
            .FirstOrDefault();

        if (existingBatch?.IsQuarantined == true)
            return ("needs_review", "This batch is quarantined and cannot receive new stock.", product.ProductId, existingBatch.BatchId);

        if (existingBatch is not null)
        {
            return (
                "ready",
                "Matching product and batch number found. On-hand quantity, expiry and available prices will be replaced with the new receipt details.",
                product.ProductId,
                existingBatch.BatchId);
        }

        return (
            "ready",
            "Existing product found. Previous on-hand stock will be marked sold out and a new batch will be created for this expiry.",
            product.ProductId,
            null);
    }

    private static (bool IsValid, string Message) ValidateParsedItem(
        InvoiceOcrParser.ParsedInvoiceItem item)
    {
        if (string.IsNullOrWhiteSpace(item.ProductName))
            return (false, "Product name was not detected.");

        if (string.IsNullOrWhiteSpace(item.BatchNumber))
            return (false, "Batch number was not detected.");

        if (!item.ExpiryDate.HasValue)
            return (false, "Expiry date was not detected.");

        if (item.Quantity is not > 0)
            return (false, "Quantity was not detected.");

        if (item.ExpiryDate.Value < GetIndiaToday())
            return (false, "Expiry date is already in the past.");

        if (item.ProductName.Length > 200 || item.BatchNumber.Length > 100)
            return (false, "Detected text is longer than the allowed field length.");

        if (item.Quantity.Value > 1_000_000m)
            return (false, "Detected quantity is too large.");

        return (true, "All required fields were detected.");
    }

    private static string? ValidateReviewItem(InvoiceReviewItemViewModel item)
    {
        if (string.IsNullOrWhiteSpace(item.ProductName))
            return "Product name is required.";

        if (item.ProductName.Length > 200)
            return "Product name must be 200 characters or fewer.";

        if (string.IsNullOrWhiteSpace(item.BatchNumber))
            return "Batch number is required.";

        if (item.BatchNumber.Length > 100)
            return "Batch number must be 100 characters or fewer.";

        if (!item.ExpiryDate.HasValue)
            return "Expiry date is required.";

        if (item.ExpiryDate.Value < GetIndiaToday())
            return "Expiry date cannot be earlier than today.";

        if (item.Quantity is not > 0)
            return "Quantity must be greater than zero.";

        if (item.Quantity.Value > 1_000_000m)
            return "Quantity is too large.";

        if (item.PurchaseUnitPrice is not > 0m)
            return "Enter the invoice purchase price before saving stock.";

        if (item.PurchaseUnitPrice.Value > 999_999_999m)
            return "Purchase price is too large.";

        if (item.Mrp is not > 0m)
            return "Enter the invoice MRP before saving stock.";

        if (item.Mrp.Value > 999_999_999m)
            return "MRP is too large.";

        return null;
    }

    private static void ApplyValidationErrors(
        InvoiceReviewViewModel model,
        IReadOnlyDictionary<long, string> errors)
    {
        foreach (var item in model.Items)
        {
            if (errors.TryGetValue(item.ImportItemId, out var error))
            {
                item.ValidationStatus = "needs_review";
                item.ValidationMessage = error;
            }
        }
    }

    private static string NormalizeKey(string? value)
    {
        var text = value?.Trim().ToUpperInvariant() ?? string.Empty;
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
    }

    private static string BatchKey(long productId, string batchNumber) =>
        $"{productId}\u001F{NormalizeKey(batchNumber)}";

    private static string BatchKey(long productId, string batchNumber, DateOnly expiryDate) =>
        BatchKey(productId, batchNumber);

    private async Task CleanupExpiredDraftsAsync(
        long profileId,
        DateTime olderThanUtc,
        CancellationToken cancellationToken)
    {
        var expiredDrafts = await _dbContext.InvoiceImports
            .AsNoTracking()
            .Include(item => item.Pages)
            .Where(item =>
                item.ProfileId == profileId &&
                item.Status == "draft" &&
                item.CreatedAt < olderThanUtc)
            .ToListAsync(cancellationToken);

        foreach (var expiredDraft in expiredDrafts)
        {
            var storagePaths = expiredDraft.Pages
                .Select(page => page.StoragePath)
                .Append(expiredDraft.StoragePath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.Ordinal);

            foreach (var storagePath in storagePaths)
            {
                try
                {
                    await _storageService.DeleteAsync(storagePath!, cancellationToken);
                }
                catch (Exception storageCleanupException)
                {
                    _logger.LogWarning(
                        storageCleanupException,
                        "Could not remove stored invoice page for expired draft {ImportId}.",
                        expiredDraft.ImportId);
                }
            }
        }

        await _dbContext.InvoiceImports
            .Where(item =>
                item.ProfileId == profileId &&
                item.Status == "draft" &&
                item.CreatedAt < olderThanUtc)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private bool TryGetProfileId(out long profileId) =>
        long.TryParse(HttpContext.Session.GetString("ProfileId"), out profileId);

    private sealed record InvoiceDuplicateCheck(
        bool IsExactDuplicate,
        string? Message,
        string? ReviewWarning);

    private sealed record AggregatedStockRow(
        InvoiceReviewItemViewModel FirstItem,
        Product Product,
        string BatchNumber,
        DateOnly ExpiryDate,
        decimal Quantity,
        decimal? PurchaseUnitPrice,
        decimal? Mrp,
        IReadOnlyList<InvoiceReviewItemViewModel> SourceItems);
}
