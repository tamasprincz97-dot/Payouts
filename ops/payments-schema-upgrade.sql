BEGIN;

ALTER TABLE public.payments ADD COLUMN IF NOT EXISTS call_started_at timestamptz;
ALTER TABLE public.payments ADD COLUMN IF NOT EXISTS cancel_requested_at timestamptz;
ALTER TABLE public.payments ADD COLUMN IF NOT EXISTS check_attempts integer NOT NULL DEFAULT 0;
CREATE INDEX IF NOT EXISTS ix_payments_check_attempts_created_at_transfer_id
    ON public.payments (check_attempts, created_at, transfer_id) WHERE status IN ('Requested', 'Unknown');

COMMIT;
