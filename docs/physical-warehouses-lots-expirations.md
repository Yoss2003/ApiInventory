# Physical warehouses, distributed stock, transfers, lots and expirations

## Status

Implementation is staged. The schema foundation, legacy-stock bridge, warehouse transfers, FEFO sales, and warehouse-aware movement lot traceability are merged or under validation in sequence. Assignments now consume lots with FEFO/FIFO and persist Issue allocations; returns restore the exact lots used by the original assignment. Reservation lifecycle, serial-unit-only operations, and article-creation writers still require a unified stock application path. The article import commit and direct article creation now assign serialized units to the same active default warehouse used for their opening stock movement. Manual stock changes from article editing now validate the default warehouse balance, respect its active reservations, and update lot balances with auditable receipt/issue allocations when lot tracking is already active. Individual and batch serialized-unit receipts, plus serial decommissioning, now apply their warehouse delta through the managed stock writer instead of relying on the legacy aggregate-stock trigger.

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

This first transfer slice deliberately rejects lot-specific lines. FEFO/FIFO is used by sales and movement issues; movement receipts create or increment traceable lots, and movement reversals invert the exact recorded lot effects. Assignment/return, reservation, serial-unit, import, and article-creation writers are not yet fully migrated. The compatibility aggregate `Article.Stock` remains unchanged by a transfer because a transfer only changes the physical location of stock, not total inventory.

## Remaining implementation sequence

### C — warehouse-aware stock application and legacy writer migration
- Move reservation availability/consumption, serial-unit-only operations, and article creation/import onto one transactional stock application service. Receipts/issues and their reversals, sales/cancellations, and assignment/return flows now have lot-aware transactional handling. On the first lot receipt for a legacy warehouse balance, the API now records that pre-existing quantity as a non-expiring `LEGACY-OPENING` lot with an auditable adjustment movement; its original expiry and supplier lot are explicitly unknown.
- Keep `Article.Stock` synchronized as a compatibility aggregate until all readers have moved to warehouse balances.
- Article-edit stock adjustments now use default-warehouse availability rather than the aggregate balance. When lot tracking exists, reductions allocate FEFO/FIFO lots and increases create a synthetic `ADJ-{movementId}` receipt lot with unknown dates, both linked to the adjustment movement. Remaining writers still need auditing before replacing the transitional trigger.
- Remove the transitional trigger only after every stock-affecting writer has been migrated.

### D — lots and expirations
- Implement lot receipt, allocation, transfer, expiry-aware stock queries, and FEFO/FIFO policy.
- Prevent expired-lot issues and reconcile lot totals against warehouse balances.

### E — verification and frontend
- Add PostgreSQL-backed concurrency, atomicity, idempotency, tenant-isolation, and lot traceability tests.
- Build the warehouse, transfer, lot, and expiration screens after the backend contracts stabilize.
- Finance, cash flow, profitability, and Gemini forecasting remain separate planned phases.
