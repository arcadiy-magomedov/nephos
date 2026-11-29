ALTER TABLE observations ADD COLUMN IF NOT EXISTS quality_score double precision NOT NULL DEFAULT 0;
ALTER TABLE observations ADD COLUMN IF NOT EXISTS embedding_norm double precision;
ALTER TABLE observations ADD COLUMN IF NOT EXISTS pose_score double precision;

CREATE TABLE person_prototypes (
    owner text NOT NULL,
    pipeline_version text NOT NULL,
    person_id uuid NOT NULL,
    prototype_index integer NOT NULL CHECK (prototype_index >= 0 AND prototype_index < 6),
    vector real[] NOT NULL CHECK (array_length(vector, 1) = 512),
    member_count integer NOT NULL CHECK (member_count > 0),
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY(owner, pipeline_version, person_id, prototype_index),
    FOREIGN KEY(owner, person_id) REFERENCES people(owner, id) ON DELETE CASCADE
);

CREATE INDEX person_prototypes_lookup ON person_prototypes(owner, pipeline_version);
CREATE INDEX observations_owner_quality ON observations(owner, track_id, quality_score DESC, confidence DESC, id DESC);
GRANT SELECT, INSERT, UPDATE, DELETE ON person_prototypes TO faces_app;

CREATE TABLE auto_cluster_assignments (
    observation_id uuid PRIMARY KEY REFERENCES observations(id) ON DELETE CASCADE,
    owner text NOT NULL,
    pipeline_version text NOT NULL,
    person_id uuid REFERENCES people(id) ON DELETE SET NULL,
    cluster_id uuid REFERENCES generated_clusters(id) ON DELETE SET NULL,
    updated_at timestamptz NOT NULL DEFAULT now(),
    FOREIGN KEY(owner, person_id) REFERENCES people(owner, id)
);

CREATE INDEX auto_cluster_assignments_owner ON auto_cluster_assignments(owner, pipeline_version, person_id);
GRANT SELECT, INSERT, UPDATE, DELETE ON auto_cluster_assignments TO faces_app;
