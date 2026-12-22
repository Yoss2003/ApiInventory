# Physical warehouses, distributed stock, transfers, lots and expirations

## Status

Implementation is staged. The initial schema foundation is merged. The legacy-stock bridge below is the compatibility stage; it does not yet claim that multi-warehouse operations, transfers, or lot-controlled issuing are complete.

## Stage A — legacy stock bridge

Migration `20261222020000_WarehouseStockLegacyBridge` performs a one-time backfill:

- Creates one default `MAIN` warehouse for each non-master inventory.
- Copies each existing article's `Article.Stock` into that warehouse's `WarehouseStock` exactly once.
- Aborts if a non-master article has a negative legacy stock value instead of silently normalizing it.
- Installs a PostgreSQL trigger that mirrors subsequent inserts and stock changes from legacy `Articles` rows into the default warehouse balance.
- Uses an inventory-scoped transaction advisory lock when resolving/creating the default warehouse.

This bridge is intentionally transitional. Existing write paths continue to use `Article.Stock`; the trigger keeps the default warehouse balance aligned while those paths are migrated. It does not support splitting stock among multiple warehouses, lot allocation, or warehouse transfer execution. Those capabilities must not be exposed as operational until a single warehouse-aware stock application service owns the mutations.

The master inventory is excluded because it is a catalog/rules scope, not a physical stock owner.

## Scope

- Introduce physical warehouses scoped to the owning company and its operational inventory context. The master inventory remains a catalog/rules scope and must not own physical quantities.
- Represent article quantities per warehouse, with database constraints preventing duplicate balances for the same article/warehouse.
- Support auditable stock transfers between warehouses, including explicit lifecycle/state transitions and atomic quantity changes.
- Track lots with identifying code, optional manufacture/expiration dates, supplier/receipt references, and quantities by warehouse.
- Provide expiration-aware stock queries and prevent issuing quantities from expired lots.
- Preserve tenant isolation and the existing developer/company-administrator authorization model.

## Non-negotiable compatibility requirements

1. `Article.Stock` remains the legacy aggregate until every stock-affecting path is migrated.
2. `Inventory.IsMaster` describes catalog/rules scope; it is not a physical warehouse.
3. `Article.LocationId` is not a physical warehouse identifier and must not be repurposed.
4. Existing production quantities must be migrated exactly once. The bridge backfill is idempotent through unique keys and `ON CONFLICT DO NOTHING`.
5. Existing sales and `InventoryReservation` behavior must remain correct under concurrent requests.
6. Transfers must be transactional, idempotent where requests can be retried, and auditable. A transfer must never create or destroy stock.
7. Lot-controlled products must enforce lot availability and expiration rules; non-lot products must retain their current behavior during rollout.

## Remaining implementation sequence

### B. Warehouse-aware stock application service

- Replace the transitional trigger with explicit, transactional stock mutations.
- Integrate receipts/issues and reversals, sales and sale cancellations, assignments and returns, reservation availability/consumption, serial-unit operations, and article creation/import.
- Preserve a single consistent available-quantity calculation under concurrency.
- Keep `Article.Stock` synchronized as a compatibility aggregate until all readers have moved to warehouse balances.

### C. Transfers and lots

- Implement draft/dispatch/receive/cancel transitions with tenant/inventory validation, row locking, idempotency, and atomic balance updates.
- Add lot-level quantity allocation and FEFO/FIFO selection where configured.
- Prevent expired lots from being issued and reconcile lot totals against warehouse balances.

### D. API and authorization

- Add balance, transfer, and lot endpoints using the established API/controller/service conventions.
- Enforce company/inventory scope on every read and write.
- Keep master catalog access separate from company-owned physical stock.
- Return stable DTOs and validation errors; do not expose persistence entities directly.

### E. Verification

- Build the API and test project.
- Add PostgreSQL-backed tests for backfill, trigger synchronization, tenant isolation, duplicate warehouse balances, insufficient stock, concurrent reservations, transfer atomicity/idempotency, lot traceability, and expired-lot rejection.
- Verify the migration against an empty database and a representative database containing legacy article stock.
- Confirm no pending EF model changes remain.
- Review CI results and the final diff before marking the stage ready for review.

## Out of scope

Frontend screens and the later finance, cash-flow, profitability, and Gemini forecasting phases belong to their separately planned PRs.
