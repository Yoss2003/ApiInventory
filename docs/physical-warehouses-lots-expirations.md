# Physical warehouses, distributed stock, transfers, lots and expirations

## Status

Draft implementation plan. This change is intentionally being developed in stages. Do not merge until the implementation, migration, tests, and CI checks are complete.

## Scope

- Introduce physical warehouses scoped to the owning company and its operational inventory context. The master inventory remains a catalog/rules scope and must not own physical quantities.
- Represent article quantities per warehouse, with database constraints preventing duplicate balances for the same article/warehouse.
- Support auditable stock transfers between warehouses, including explicit lifecycle/state transitions and atomic quantity changes.
- Track lots with identifying code, optional manufacture/expiration dates, supplier/receipt references, and quantities by warehouse.
- Provide expiration-aware stock queries and prevent issuing quantities from expired lots.
- Preserve tenant isolation and the existing developer/company-administrator authorization model.

## Non-negotiable compatibility requirements

1. `Article.Stock` is currently used by existing inventory, sales, movement, and reservation flows. It must not be removed or reinterpreted until every stock-affecting path has been migrated.
2. `Inventory.IsMaster` describes catalog/rules scope; it is not a physical warehouse.
3. `Article.LocationId` is not a physical warehouse identifier and must not be repurposed.
4. Existing production quantities must be migrated exactly once. The migration must not duplicate stock or silently discard quantities.
5. Existing sales and `InventoryReservation` behavior must remain correct under concurrent requests. Stock deductions and reservation checks must use a single consistent source of truth.
6. Transfers must be transactional, idempotent where requests can be retried, and auditable. A transfer must never create or destroy stock.
7. Lot-controlled products must enforce lot availability and expiration rules; non-lot products must retain their current behavior during rollout.

## Implementation sequence

### A. Domain and persistence
- Inspect the complete article, movement, reservation, sale, serial-unit, unit-operation, repository, and locking paths.
- Add warehouse, warehouse stock, transfer/header-line, lot, and lot-stock domain models only after their ownership and invariants are confirmed.
- Configure indexes, foreign keys, precision, delete behavior, and uniqueness in EF Core.
- Update the EF model snapshot and create a generated migration from the actual model. Do not hand-author a migration that leaves the snapshot inconsistent.

### B. Stock consistency
- Define and document the transition from legacy article-level stock to warehouse balances.
- Implement one atomic stock service for receipts, issues, reservations, releases, and transfers.
- Integrate all existing stock mutation paths before making warehouse balances authoritative.
- Use database transactions and concurrency protection; reject insufficient-stock and invalid-lot operations.

### C. API and authorization
- Add warehouse, balance, transfer, and lot endpoints using the established API/controller/service conventions.
- Enforce company/inventory scope on every read and write.
- Keep master catalog access separate from company-owned physical stock.
- Return stable DTOs and validation errors; do not expose persistence entities directly.

### D. Verification
- Build the API and test project.
- Run existing tests and add tests for tenant isolation, duplicate warehouse balances, stock migration, insufficient stock, concurrent reservations, transfer atomicity/idempotency, lot traceability, and expired-lot rejection.
- Verify the migration against an empty database and a representative database containing legacy article stock.
- Confirm no pending EF model changes remain.
- Review CI results and the final diff before marking this PR ready for review.

## Acceptance criteria

- Existing production stock is preserved exactly once after migration.
- Existing sales, reservations, movements, and serial/unit operations remain correct.
- Warehouse transfers preserve total stock and are auditable.
- Lot quantities reconcile with warehouse balances.
- Expired lots cannot be issued where expiration control applies.
- Cross-company access is rejected.
- EF migration and snapshot are synchronized.
- Build, automated tests, and repository CI pass.

## Out of scope

Frontend screens and the later finance, cash-flow, profitability, and Gemini forecasting phases belong to their separately planned PRs.
