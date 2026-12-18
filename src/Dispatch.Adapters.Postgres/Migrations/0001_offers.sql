-- Offer status: 0 pending, 1 accepted, 2 declined, 3 expired, 4 completed.

CREATE TABLE orders (
    id            bigint PRIMARY KEY,
    arrival       bigint GENERATED ALWAYS AS IDENTITY,
    latitude      double precision NOT NULL,
    longitude     double precision NOT NULL,
    food_ready_at timestamptz NOT NULL
);

CREATE TABLE offers (
    id         uuid PRIMARY KEY,
    order_id   bigint NOT NULL REFERENCES orders (id),
    courier_id bigint NOT NULL,
    expires_at timestamptz NOT NULL,
    status     smallint NOT NULL CHECK (status BETWEEN 0 AND 4),
    version    integer NOT NULL
);

-- The last line of defense: whatever the application believes, an order has one live offer and is
-- never offered again after delivery, and a courier has one live offer.
CREATE UNIQUE INDEX offers_one_per_order ON offers (order_id) WHERE status IN (0, 1, 4);
CREATE UNIQUE INDEX offers_one_per_courier ON offers (courier_id) WHERE status IN (0, 1);
CREATE INDEX offers_pending_deadline ON offers (expires_at) WHERE status = 0;

-- One row per state an offer reached, written in the same statement as the change.
CREATE TABLE outbox (
    id           bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    offer_id     uuid NOT NULL,
    order_id     bigint NOT NULL,
    courier_id   bigint NOT NULL,
    expires_at   timestamptz NOT NULL,
    status       smallint NOT NULL,
    version      integer NOT NULL,
    occurred_at  timestamptz NOT NULL,
    published_at timestamptz
);

CREATE INDEX outbox_unpublished ON outbox (id) WHERE published_at IS NULL;
