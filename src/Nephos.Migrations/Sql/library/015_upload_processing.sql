ALTER TABLE catalog_uploads ADD COLUMN trace_parent text;
ALTER TABLE catalog_blobs
    ADD COLUMN preview_attempts integer NOT NULL DEFAULT 0,
    ADD COLUMN preview_next_attempt_at timestamptz NOT NULL DEFAULT now();
