CREATE TABLE executions (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    proposal_id uuid NOT NULL UNIQUE REFERENCES proposals (id),
    incident_id uuid NOT NULL REFERENCES incidents (id) ON DELETE CASCADE,
    proposal_hash text NOT NULL,
    kind text NOT NULL,
    target text,
    override_ref text,
    status text NOT NULL CHECK (status IN ('held', 'created', 'applied', 'expired', 'rejected', 'failed', 'unsupported')),
    message text,
    expires_at timestamptz,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL
);

CREATE INDEX executions_incident_idx ON executions (incident_id);
CREATE INDEX executions_open_idx ON executions (status) WHERE status IN ('held', 'created', 'applied');
