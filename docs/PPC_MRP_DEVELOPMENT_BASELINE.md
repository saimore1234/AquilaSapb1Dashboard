# PPC / MRP development baseline

For: developers continuing planning work. Written 1 December 2026.

**Starting point of the release 2 work:** commit `6b4ff2e` on `feature/ppc-mrp-module`, which preserved the planning module and the Sales by Item change that were already live.

**At that point the following existed:** sales order demand, production plans with approval, MRP calculation (not saved), BOM explorer, item master, inventory and open supply views, production order list, Gantt for draft plan lines.

**Gaps found at that point:** the same sales order quantity could be planned more than once; MRP results could not be saved, reviewed or approved; no reject, cancel or close; no BOM export or comparison.

Current state: `MANUFACTURING_IMPLEMENTATION.md`. Release and test status: `DEVELOPMENT_STATUS.md`.

**Do not rely on this file for current facts.** Check the repository.
