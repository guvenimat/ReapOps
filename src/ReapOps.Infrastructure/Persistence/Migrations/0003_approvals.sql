CREATE TABLE proposals (
    id uuid PRIMARY KEY,
    incident_id uuid NOT NULL REFERENCES incidents (id) ON DELETE CASCADE,
    diagnosis_id uuid REFERENCES diagnoses (id) ON DELETE SET NULL,
    action_id text NOT NULL,
    parameters jsonb NOT NULL,
    risk text NOT NULL CHECK (risk IN ('none', 'low', 'medium', 'high')),
    hash text NOT NULL,
    required_approvals int NOT NULL CHECK (required_approvals > 0),
    status text NOT NULL CHECK (status IN ('pending', 'approved', 'rejected', 'expired')),
    created_by text NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    closed_by text,
    close_reason text,
    closed_at timestamptz,
    version int NOT NULL DEFAULT 0
);

CREATE INDEX proposals_incident_idx ON proposals (incident_id, created_at DESC);
CREATE INDEX proposals_pending_idx ON proposals (expires_at) WHERE status = 'pending';

CREATE TABLE approvals (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    proposal_id uuid NOT NULL REFERENCES proposals (id) ON DELETE CASCADE,
    approved_by text NOT NULL,
    proposal_hash text NOT NULL,
    at timestamptz NOT NULL
);

CREATE UNIQUE INDEX approvals_once_per_operator_idx ON approvals (proposal_id, lower(approved_by));

CREATE TABLE audit_log (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    at timestamptz NOT NULL,
    actor text NOT NULL,
    action text NOT NULL,
    target_type text NOT NULL,
    target_id text NOT NULL,
    proposal_hash text,
    reason text,
    details jsonb NOT NULL DEFAULT '{}'
);

CREATE INDEX audit_log_at_idx ON audit_log (at DESC, id DESC);

CREATE FUNCTION audit_log_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'audit_log is append-only';
END;
$$;

CREATE TRIGGER audit_log_no_change BEFORE UPDATE OR DELETE ON audit_log
    FOR EACH ROW EXECUTE FUNCTION audit_log_append_only();

CREATE TRIGGER audit_log_no_truncate BEFORE TRUNCATE ON audit_log
    FOR EACH STATEMENT EXECUTE FUNCTION audit_log_append_only();

CREATE TABLE settings (
    key text PRIMARY KEY,
    value text NOT NULL,
    updated_by text,
    updated_at timestamptz,
    reason text
);

INSERT INTO settings (key, value) VALUES ('execution_enabled', 'true');
