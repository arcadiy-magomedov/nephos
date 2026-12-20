CREATE TABLE catalog_blobs (
    id uuid PRIMARY KEY,
    sha256 text NOT NULL UNIQUE CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    object_key text NOT NULL UNIQUE,
    size bigint NOT NULL CHECK (size > 0),
    deleting boolean NOT NULL DEFAULT false,
    preview_lease_id uuid,
    preview_lease_until timestamptz,
    created_at timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE assets ADD COLUMN blob_id uuid REFERENCES catalog_blobs(id);
CREATE INDEX assets_blob ON assets(blob_id) WHERE blob_id IS NOT NULL;

CREATE TABLE catalog_uploads (
    id uuid PRIMARY KEY,
    subject text NOT NULL,
    library_id uuid NOT NULL,
    file_name text NOT NULL,
    media_type text NOT NULL,
    size bigint NOT NULL CHECK (size > 0 AND size <= 8589934592),
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    captured_at timestamptz NOT NULL,
    resource_set_id uuid,
    chunk_size integer NOT NULL CHECK (chunk_size BETWEEN 5242880 AND 67108864),
    object_key text NOT NULL UNIQUE,
    multipart_id text,
    state text NOT NULL CHECK (state IN ('creating','uploading','verifying','ready','failed','cancelled')),
    error text,
    verify_lease_id uuid,
    verify_lease_until timestamptz,
    next_attempt_at timestamptz NOT NULL DEFAULT now(),
    attempts integer NOT NULL DEFAULT 0,
    created_at timestamptz NOT NULL DEFAULT now(),
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX catalog_uploads_work ON catalog_uploads(next_attempt_at) WHERE state='verifying';
CREATE INDEX catalog_uploads_pending_hash ON catalog_uploads(sha256) WHERE state IN ('creating','uploading','verifying');
CREATE TABLE catalog_upload_parts (
    upload_id uuid NOT NULL REFERENCES catalog_uploads(id),
    part integer NOT NULL CHECK (part BETWEEN 0 AND 9999),
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    etag text,
    lease_id uuid,
    lease_until timestamptz,
    PRIMARY KEY (upload_id,part)
);
CREATE TABLE catalog_retention_holds (
    asset_id uuid PRIMARY KEY REFERENCES assets(id),
    blob_id uuid NOT NULL REFERENCES catalog_blobs(id),
    hold_id uuid NOT NULL,
    retained_until timestamptz NOT NULL
);
CREATE INDEX catalog_holds_blob ON catalog_retention_holds(blob_id,retained_until);
CREATE TABLE catalog_object_garbage (
    object_key text PRIMARY KEY,
    created_at timestamptz NOT NULL DEFAULT now()
);
GRANT SELECT,INSERT,UPDATE,DELETE ON catalog_blobs,catalog_uploads,catalog_upload_parts,
    catalog_retention_holds,catalog_object_garbage TO library_app;

CREATE FUNCTION lock_library_uploader(who text, destination uuid) RETURNS boolean
LANGUAGE sql SECURITY DEFINER SET search_path=public,pg_temp AS $$
    SELECT true FROM principals p JOIN library_members m ON m.subject=p.subject
    WHERE p.subject=who AND p.enabled AND m.library_id=destination
    FOR SHARE OF p,m;
$$;
REVOKE ALL ON FUNCTION lock_library_uploader(text,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION lock_library_uploader(text,uuid) TO library_app;
