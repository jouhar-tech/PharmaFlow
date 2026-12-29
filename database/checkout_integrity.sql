-- Apply before the application upgrade. Legacy rows retain unknown MRP.
BEGIN;
ALTER TABLE public.product_batches ADD COLUMN IF NOT EXISTS mrp numeric(14,2) CHECK (mrp > 0);
ALTER TABLE public.sales_bills ADD COLUMN IF NOT EXISTS checkout_id uuid,
    ADD COLUMN IF NOT EXISTS checkout_hash text;
CREATE UNIQUE INDEX IF NOT EXISTS ux_bill_checkout ON public.sales_bills(profile_id, checkout_id)
WHERE checkout_id IS NOT NULL;
COMMIT;
