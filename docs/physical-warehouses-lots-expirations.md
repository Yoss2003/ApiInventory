# Physical warehouses, distributed stock, transfers, lots and expirations

## Status

Implementation is staged. The schema foundation and legacy-stock bridge are merged. Warehouse transfer execution is introduced as a controlled first operational workflow; lot allocation and migration of all legacy stock writers remain separate work.

## Stage A — legacy stock bridge

Migrations `20261222020000_WarehouseStockLegacyBridge` and `20261222030000_WarehouseStockDeltaUpsertFix` create a default warehouse for each non-master inventory, backfill legacy article quantities once, and synchronize subsequent legacy `Articles.Stock` changes to the default warehouse. The bridge excludes master inventories and protects non-negative warehouse balances.

## Stage B — transfer execution

The API exposes `/api/WarehouseTransfers`:
- `GET` lists transfers in inventories the caller can access.
- `POST` creates an idempotent draft with a bounded set of article lines.
- `POST {id}/complete` atomically subtracts from the source warehouse and adds to the destination warehouse in one database transaction.
- `POST {id}/cancel` cancels drafts only. Completed transfers are immutable and require a compensating movement rather than destructive edits.
- Source and destination must be active warehouses in the same operational inventory and company; articles must belong to that inventory.
- The completion operation rejects insufficient source stock and checks the inventory's currently available quantity so reserved quantities are not transferred.
- Repeating completion or cancellation is idempotent for an already completed/cancelled transfer.

This first transfer slice deliberately rejects lot-specific lines. Lot traceability, FEFO/FIFO, dispatch/receipt separation, and all legacy sales/reservation/assignment stock writers are not claimed complete. The compatibility aggregate `Article.Stock` remains unchanged by a transfer because a transfer only changes the physical location of stock, not total inventory.

## Remaining implementation sequence

### C — warehouse-aware stock application and legacy writer migration
- Move receipts/issues and reversals, sales/cancellations, assignments/returns, reservation availability/consumption, serial-unit operations, and article creation/import onto one transactional stock application service.
- Keep `Article.Stock` synchronized as a compatibility aggregate until all readers have moved to warehouse balances.
- Remove the transitional trigger only after every stock-affecting writer has been migrated.

### D — lots and expirations
- Implement lot receipt, allocation, transfer, expiry-aware stock queries, and FEFO/FIFO policy.
- Prevent expired-lot issues and reconcile lot totals against warehouse balances.

### E — verification and frontend
- Add PostgreSQL-backed concurrency, atomicity, idempotency, tenant-isolation, and lot traceability tests.
- Build the warehouse, transfer, lot, and expiration screens after the backend contracts stabilize.
- Finance, cash flow, profitability, and Gemini forecasting remain separate planned phases.
