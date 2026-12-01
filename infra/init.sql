\set ON_ERROR_STOP on
CREATE ROLE booking_app LOGIN PASSWORD 'local-booking-password';
CREATE ROLE notifications_app LOGIN PASSWORD 'local-notifications-password';
CREATE DATABASE notifications;
REVOKE CONNECT ON DATABASE booking FROM PUBLIC;
REVOKE CONNECT ON DATABASE notifications FROM PUBLIC;
GRANT CONNECT ON DATABASE booking TO booking_app;
GRANT CONNECT ON DATABASE notifications TO notifications_app;

CREATE EXTENSION btree_gist;

CREATE TABLE restaurant_tables (
    id uuid PRIMARY KEY,
    number integer NOT NULL UNIQUE CHECK (number > 0),
    capacity integer NOT NULL CHECK (capacity > 0)
);

INSERT INTO restaurant_tables (id, number, capacity) VALUES
    ('10000000-0000-0000-0000-000000000001', 1, 2),
    ('10000000-0000-0000-0000-000000000002', 2, 4),
    ('10000000-0000-0000-0000-000000000003', 3, 6);

CREATE TABLE reservations (
    id uuid PRIMARY KEY,
    table_id uuid NOT NULL REFERENCES restaurant_tables(id),
    starts_at timestamptz NOT NULL,
    ends_at timestamptz NOT NULL,
    guests integer NOT NULL CHECK (guests > 0),
    cancelled_at timestamptz,
    CHECK (starts_at < ends_at),
    CONSTRAINT reservations_no_overlap EXCLUDE USING gist (
        table_id WITH =,
        tstzrange(starts_at, ends_at, '[)') WITH &&
    ) WHERE (cancelled_at IS NULL)
);

CREATE TABLE outbox (
    sequence bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    reservation_id uuid NOT NULL REFERENCES reservations(id),
    payload text NOT NULL,
    published_at timestamptz
);

CREATE INDEX outbox_pending ON outbox (sequence) WHERE published_at IS NULL;

GRANT SELECT ON restaurant_tables TO booking_app;
GRANT SELECT, INSERT, UPDATE ON reservations, outbox TO booking_app;
GRANT USAGE ON SEQUENCE outbox_sequence_seq TO booking_app;

\connect notifications
CREATE TABLE notifications (
    event_id uuid PRIMARY KEY,
    reservation_id uuid NOT NULL,
    type text NOT NULL,
    occurred_at timestamptz NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE INDEX notifications_reservation_id ON notifications (reservation_id, occurred_at);
GRANT SELECT, INSERT ON notifications TO notifications_app;

