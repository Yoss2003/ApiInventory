# Physical warehouses, distributed stock, transfers, lots and expirations

## Status

The schema foundation, warehouse transfers, FEFO sales, warehouse-aware movement lot traceability, reservation lifecycle, serial-unit operations, article creation/import, article-edit adjustments, assignment/return, movement/reversal, and serial-unit decommissioning are implemented. All operational physical-stock deltas now pass through the shared managed stock writer, which updates the selected warehouse and the compatibility aggregate in the same transaction. Lot allocation remains attached to the originating movement and preserves exact-lot restoration on returns and reversals. The PostgreSQL bridge trigger remains installed as a compatibility fallback, but current application write paths no longer depend on it. Group 1 (stock-writer migration) is complete; the next stage is physical reconciliation and PostgreSQL-backed consistency testing.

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

This first transfer slice deliberately rejects lot-specific lines. FEFO/FIFO is used by sales and movement issues; movement receipts create or increment traceable lots, and movement reversals invert the exact recorded lot effects. Assignment/return, reservation, serial-unit, import, and article-creation writers now use the managed stock writer. The compatibility aggregate `Article.Stock` remains unchanged by a transfer because a transfer only changes the physical location of stock, not total inventory.

## Remaining implementation sequence

### C — warehouse-aware stock application and legacy writer migration
- Route every operational stock delta through `WarehouseSaleStockWriter`: sales and payment settlement, serial-unit receipt/batch/decommission, manual article edits, assignment/return, movement/reversal, article creation, and Excel import commit. Receipts/issues and their reversals, sales/cancellations, and assignment/return flows retain their lot allocations. On the first lot receipt for a legacy warehouse balance, the API records the pre-existing quantity as a non-expiring `LEGACY-OPENING` lot with an auditable adjustment movement; its original expiry and supplier lot are explicitly unknown.
- Keep `Article.Stock` synchronized as a compatibility aggregate until all readers have moved to warehouse balances.
- Article-edit stock adjustments use default-warehouse availability rather than the aggregate balance. When lot tracking exists, reductions allocate FEFO/FIFO lots and increases create a synthetic `ADJ-{movementId}` receipt lot with unknown dates, both linked to the adjustment movement.
- The transitional trigger remains only as a rollback/compatibility fallback. Managed writes bypass it; no active application stock writer relies on it. Its physical removal is deferred until reconciliation verifies production balances.

### D — lots and expirations
- Implement lot receipt, allocation, transfer, expiry-aware stock queries, and FEFO/FIFO policy.
- Prevent expired-lot issues and reconcile lot totals against warehouse balances.

### E — verification and frontend
- Add PostgreSQL-backed concurrency, atomicity, idempotency, tenant-isolation, and lot traceability tests.
- Build the warehouse, transfer, lot, and expiration screens after the backend contracts stabilize.
- Finance, cash flow, profitability, and Gemini forecasting remain separate planned phases.
