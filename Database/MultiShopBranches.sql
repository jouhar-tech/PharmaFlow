-- PharmaHex multi-shop support
BEGIN;

-- Apply this SQL to the Supabase database before deploying the matching application code.
-- Existing profiles remain the primary shop for their owner. New shop profiles point to
-- that primary profile through owner_profile_id. All existing business tables continue
-- to use profile_id as their tenant boundary; no historical stock/bill/customer rows move.

ALTER TABLE public.profiles
    ADD COLUMN IF NOT EXISTS owner_profile_id bigint NULL;

-- The primary/first shop is represented by owner_profile_id IS NULL.
-- Secondary shop profiles contain the primary profiles.id in owner_profile_id.

DO $$
DECLARE
    user_id_attnum smallint;
    constraint_record record;
    index_record record;
BEGIN
    SELECT attnum
    INTO user_id_attnum
    FROM pg_attribute
    WHERE attrelid = 'public.profiles'::regclass
      AND attname = 'user_id'
      AND NOT attisdropped;

    IF user_id_attnum IS NOT NULL THEN
        -- A user may own multiple shop profiles, so remove a single-column UNIQUE
        -- constraint on profiles.user_id if the current schema has one.
        FOR constraint_record IN
            SELECT conname
            FROM pg_constraint
            WHERE conrelid = 'public.profiles'::regclass
              AND contype = 'u'
              AND conkey = ARRAY[user_id_attnum]::smallint[]
        LOOP
            EXECUTE format(
                'ALTER TABLE public.profiles DROP CONSTRAINT %I',
                constraint_record.conname
            );
        END LOOP;

        -- Also remove a standalone single-column unique index if it is not owned
        -- by a constraint. Do not touch the primary key or composite unique indexes.
        FOR index_record IN
            SELECT indexrelid::regclass AS index_name
            FROM pg_index
            WHERE indrelid = 'public.profiles'::regclass
              AND indisunique
              AND NOT indisprimary
              AND indnkeyatts = 1
              AND indkey[0] = user_id_attnum
              AND NOT EXISTS (
                  SELECT 1
                  FROM pg_constraint
                  WHERE conindid = pg_index.indexrelid
              )
        LOOP
            EXECUTE format('DROP INDEX IF EXISTS %s', index_record.index_name);
        END LOOP;
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'fk_profiles_owner_profile_id'
          AND conrelid = 'public.profiles'::regclass
    ) THEN
        ALTER TABLE public.profiles
            ADD CONSTRAINT fk_profiles_owner_profile_id
            FOREIGN KEY (owner_profile_id)
            REFERENCES public.profiles(id)
            ON DELETE CASCADE;
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS ix_profiles_owner_profile_id
    ON public.profiles(owner_profile_id);

-- Keep root login lookup efficient after profiles can share user_id.
CREATE INDEX IF NOT EXISTS ix_profiles_user_id_owner_profile_id
    ON public.profiles(user_id, owner_profile_id);

-- Prevent an owner from accidentally creating two shops with the same name,
-- regardless of case/leading/trailing spaces. The root shop and its child shops
-- share the same coalesced owner key.
CREATE UNIQUE INDEX IF NOT EXISTS ux_profiles_owner_shop_name
    ON public.profiles(
        user_id,
        COALESCE(owner_profile_id, id),
        LOWER(BTRIM(business_name))
    )
    WHERE business_name IS NOT NULL
      AND BTRIM(business_name) <> '';

-- A secondary profile can never own itself.
DO $mshop$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_profiles_owner_not_self'
          AND conrelid = 'public.profiles'::regclass
    ) THEN
        ALTER TABLE public.profiles
            ADD CONSTRAINT ck_profiles_owner_not_self
            CHECK (owner_profile_id IS NULL OR owner_profile_id <> id);
    END IF;
END $mshop$;

COMMIT;
