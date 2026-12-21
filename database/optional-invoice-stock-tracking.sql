-- PharmaHex: support explicitly confirmed missing batch and expiry details.
-- Run once in the Supabase SQL editor before deploying this application version.
-- Existing tracked records are preserved; no artificial batch numbers or expiry dates are written.

BEGIN;

-- Supplier invoice drafts keep a non-null text value for their OCR row, but store
-- independent confirmations when the actual product packaging has no such label.
ALTER TABLE public.invoice_import_items
    ADD COLUMN IF NOT EXISTS manufacturing_date DATE NULL,
    ADD COLUMN IF NOT EXISTS batch_number_not_on_pack_confirmed BOOLEAN NOT NULL DEFAULT FALSE,
    ADD COLUMN IF NOT EXISTS expiry_not_on_pack_confirmed BOOLEAN NOT NULL DEFAULT FALSE;

-- Inventory batches may legitimately lack one or both tracking labels after the
-- pharmacist has explicitly confirmed that the information is not printed.
ALTER TABLE public.product_batches
    ALTER COLUMN batch_number DROP NOT NULL,
    ALTER COLUMN expiry_date DROP NOT NULL;

-- Preserve the nullable values in the immutable bill-item snapshot as well.
ALTER TABLE public.sales_bill_items
    ALTER COLUMN batch_number DROP NOT NULL,
    ALTER COLUMN expiry_date DROP NOT NULL;

COMMIT;

-- Verify nullable inventory/sales columns and confirmation audit fields.
SELECT table_name, column_name, is_nullable, column_default
FROM information_schema.columns
WHERE table_schema = 'public'
  AND (
      (table_name = 'product_batches' AND column_name IN ('batch_number', 'expiry_date')) OR
      (table_name = 'sales_bill_items' AND column_name IN ('batch_number', 'expiry_date')) OR
      (table_name = 'invoice_import_items' AND column_name IN ('batch_number_not_on_pack_confirmed', 'expiry_not_on_pack_confirmed'))
  )
ORDER BY table_name, column_name;
