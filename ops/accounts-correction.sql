BEGIN;

CREATE TABLE IF NOT EXISTS public.account_corrections (
    correction_id uuid PRIMARY KEY,
    transfer_id uuid NOT NULL REFERENCES public.reservations (transfer_id),
    operation text NOT NULL,
    evidence text NOT NULL,
    payment_status text NOT NULL,
    amount numeric(18, 2) NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE OR REPLACE FUNCTION public.correct_reservation(
    p_correction_id uuid, p_transfer_id uuid, p_operation text, p_payment_status text, p_evidence text
) RETURNS boolean LANGUAGE plpgsql SET search_path = pg_catalog, public, pg_temp AS $$
DECLARE
    expected_status text;
    new_status text;
    account_to_correct uuid;
    reservation public.reservations%ROWTYPE;
BEGIN
    IF p_correction_id IS NULL OR p_correction_id = '00000000-0000-0000-0000-000000000000'
        OR p_evidence IS NULL OR p_evidence ~ '^[[:space:]]*$' THEN
        RETURN false;
    END IF;

    IF p_operation = 'CreditSettled' AND p_payment_status IN ('Rejected', 'Cancelled') THEN
        expected_status := 'Settled';
        new_status := 'Released';
    ELSIF p_operation = 'DebitReleased' AND p_payment_status = 'Accepted' THEN
        expected_status := 'Released';
        new_status := 'Settled';
    ELSE
        RETURN false;
    END IF;

    -- Release acquires the account before saving the reservation. Use the same lock order here.
    SELECT account_id INTO account_to_correct FROM public.reservations WHERE transfer_id = p_transfer_id;
    IF account_to_correct IS NULL THEN
        RETURN false;
    END IF;
    PERFORM 1 FROM public.accounts WHERE id = account_to_correct FOR UPDATE;
    IF NOT FOUND THEN
        RETURN false;
    END IF;
    SELECT * INTO reservation FROM public.reservations
    WHERE transfer_id = p_transfer_id FOR UPDATE;
    IF NOT FOUND OR reservation.status <> expected_status OR reservation.account_id IS DISTINCT FROM account_to_correct
        OR reservation.amount <= 0 THEN
        RETURN false;
    END IF;

    INSERT INTO public.account_corrections (correction_id, transfer_id, operation, evidence, payment_status, amount)
    VALUES (p_correction_id, p_transfer_id, p_operation, p_evidence, p_payment_status, reservation.amount)
    ON CONFLICT (correction_id) DO NOTHING;
    IF NOT FOUND THEN
        RETURN false;
    END IF;

    UPDATE public.accounts SET available = available +
        CASE WHEN p_operation = 'CreditSettled' THEN reservation.amount ELSE -reservation.amount END
    WHERE id = reservation.account_id;
    UPDATE public.reservations SET status = new_status, updated_at = now()
    WHERE transfer_id = p_transfer_id;
    RETURN true;
END;
$$;

COMMIT;
