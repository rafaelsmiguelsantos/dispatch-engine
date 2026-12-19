-- Offer status, continued: 5 cancelled, 6 unconfirmed (accepted, and nobody reported the delivery).

ALTER TABLE orders
    ADD COLUMN owner text NOT NULL DEFAULT '',
    ADD COLUMN cancelled_at timestamptz;

ALTER TABLE offers
    DROP CONSTRAINT offers_status_check,
    ADD CONSTRAINT offers_status_check CHECK (status BETWEEN 0 AND 6);

-- From now on expires_at of an accepted offer is the delivery deadline. Those already accepted get a
-- full one, or the first sweep would close all of them.
UPDATE offers SET expires_at = now() + interval '2 hours' WHERE status = 1;

-- An unconfirmed delivery may have happened: the order is not offered again.
DROP INDEX offers_one_per_order;
CREATE UNIQUE INDEX offers_one_per_order ON offers (order_id) WHERE status IN (0, 1, 4, 6);

DROP INDEX offers_pending_deadline;
CREATE INDEX offers_live_deadline ON offers (expires_at) WHERE status IN (0, 1);

CREATE INDEX outbox_published ON outbox (published_at) WHERE published_at IS NOT NULL;
