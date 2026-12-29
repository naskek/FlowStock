BEGIN;

-- One immutable business production credit per transferred component. No ledger,
-- historical PRD, or pallet ownership is rewritten. Source line is the actual
-- restored line (the original historical line may have been deleted at adoption).
CREATE TABLE order_coverage_production_credits (
    transfer_line_id BIGINT PRIMARY KEY REFERENCES order_coverage_transfer_lines(id) ON DELETE CASCADE,
    source_order_line_id BIGINT NOT NULL CHECK (source_order_line_id > 0),
    qty DOUBLE PRECISION NOT NULL CHECK (qty > 0)
);

CREATE INDEX ix_order_coverage_production_credits_source_line
    ON order_coverage_production_credits(source_order_line_id);

COMMIT;
