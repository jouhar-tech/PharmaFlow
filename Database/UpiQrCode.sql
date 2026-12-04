-- Shop UPI QR image used on generated bills when the payment method is UPI.
-- Run this script once in the PharmaHex-Production Supabase SQL Editor before deploying.

ALTER TABLE public.profiles
    ADD COLUMN IF NOT EXISTS upi_qr_code_url TEXT;

INSERT INTO storage.buckets (id, name, public, file_size_limit, allowed_mime_types)
VALUES (
    'pharmacy-upi-qr',
    'pharmacy-upi-qr',
    TRUE,
    5242880,
    ARRAY['image/jpeg', 'image/png', 'image/webp']::text[]
)
ON CONFLICT (id) DO UPDATE
SET public = TRUE,
    file_size_limit = EXCLUDED.file_size_limit,
    allowed_mime_types = EXCLUDED.allowed_mime_types;

DROP POLICY IF EXISTS "pharmacy upi qr owner upload" ON storage.objects;
CREATE POLICY "pharmacy upi qr owner upload"
ON storage.objects
FOR INSERT
TO authenticated
WITH CHECK (
    bucket_id = 'pharmacy-upi-qr'
    AND (storage.foldername(name))[1] = auth.uid()::text
    AND (storage.foldername(name))[2] = 'upi-qr'
);

DROP POLICY IF EXISTS "pharmacy upi qr owner delete" ON storage.objects;
CREATE POLICY "pharmacy upi qr owner delete"
ON storage.objects
FOR DELETE
TO authenticated
USING (
    bucket_id = 'pharmacy-upi-qr'
    AND (storage.foldername(name))[1] = auth.uid()::text
    AND (storage.foldername(name))[2] = 'upi-qr'
);

DROP POLICY IF EXISTS "pharmacy upi qr public read" ON storage.objects;
CREATE POLICY "pharmacy upi qr public read"
ON storage.objects
FOR SELECT
TO public
USING (bucket_id = 'pharmacy-upi-qr');

-- Verification
SELECT
    column_name,
    data_type
FROM information_schema.columns
WHERE table_schema = 'public'
  AND table_name = 'profiles'
  AND column_name = 'upi_qr_code_url';

SELECT id, name, public, file_size_limit, allowed_mime_types
FROM storage.buckets
WHERE id = 'pharmacy-upi-qr';
