ALTER TABLE executions
    ADD COLUMN verification_status text CHECK (verification_status IN ('verifying', 'verified', 'not_improved', 'worse', 'inconclusive')),
    ADD COLUMN verification_started_at timestamptz,
    ADD COLUMN verification_ends_at timestamptz,
    ADD COLUMN verification_detail text,
    ADD COLUMN verification_decided_at timestamptz,
    ADD COLUMN follow_up_proposal_id uuid REFERENCES proposals (id) ON DELETE SET NULL;

CREATE INDEX executions_verifying_idx ON executions (created_at) WHERE verification_status = 'verifying';
