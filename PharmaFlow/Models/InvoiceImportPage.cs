namespace PharmaFlow.Models;

public sealed class InvoiceImportPage
{
    public long InvoicePageId { get; set; }
    public long ImportId { get; set; }
    public int PageNumber { get; set; }
    public string OriginalFileName { get; set; } = string.Empty;
    public string StoragePath { get; set; } = string.Empty;
    public string? StorageContentType { get; set; }
    public string ContentSha256 { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public InvoiceImport Import { get; set; } = null!;
}