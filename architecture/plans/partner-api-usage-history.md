# Partner API: Usage Over Longer Periods

**Type:** Plan
**Status:** Proposed
**Last verified:** 2026-12-20
**Code:** `m4d/PublicApi/PartnerUsageReader.cs`, `m4d/Views/PartnerKeys/Usage.cshtml`, `m4d-api/UsageMeter.cs`

The [partner API](../infrastructure/partner-api.md#the-30-day-usage-page)'s usage page shows a
client's last 30 days. The usage table keeps every day forever (Table Storage has no expiry, and
a year is 365 small rows per client), so the data for longer views is already there. Application
Insights isn't: the workspace keeps 30 days. These options aren't mutually exclusive; the first
two are cheap and cover settlement.

| Option | What it gives | Cost and effort | Fits |
| --- | --- | --- | --- |
| **A. Range and monthly rollup on the same page** | A range selector (30 days, 90 days, 12 months, a calendar month) and, past 90 days, a row per month instead of per day. Computed on read from the client's partition: one query, no new storage. | Small. Mostly view and report code; the reader already takes a date range. | Recommended first. Shows how volume is trending, for admins and partners alike. |
| **B. CSV download** | The same rows for any range as CSV, for the partner's own reporting and for invoicing against a tiered fee. | Small, alongside A. | Recommended with A. The self-verifying volume numbers settlement needs, in a form both sides can keep. |
| **C. Partner-facing `/v1/usage` on the API** | The partner's backend pulls its own daily counts with its API key and reconciles automatically, without signing in. Served by the function from the same table, so it works when the web app is down. | Medium: a new endpoint and its contract, and a decision on whether usage calls count toward limits (they shouldn't). | When a partner asks for it, or once there's more than one partner. |
| **D. Monthly settlement snapshot in SQL** | At month end (a timer, or an admin **Close month** action), copy each client's month totals into a `PartnerUsageMonths` table and mark the month closed. The invoice basis then can't move if a late flush lands. | Medium: a table, a migration, a job or action. | When billing starts. Pairs with A, whose monthly view would read closed months from here. |
| **E. Hourly rows** | A second table, `usageHourly` (RowKey `yyyy-MM-ddTHH`), for the shape of a day: the peak hour, and when rate-limited minutes cluster. | Small in the function (one more row per flush), plus a chart. Writes double, still negligible. | Capacity planning, if a partner's peaks start to approach the rate limit. Not needed for settlement. |
| **F. Longer Log Analytics retention plus a workbook** | KQL over the per-request `Resolved {Match} by {Method} for {Client}` lines: latency by client, match-method trends, anything the table doesn't count. | Retention past 30 days is billed per GB-month; a workbook lives only in the portal. Sampling makes counts approximate. | Diagnostics, not settlement. Only if per-request detail beyond 30 days is ever needed. |

**Recommendation:** A and B together as the next small PR, D when the first invoice is due, and C
or E only on demand.

## Related

- [partner-api](../infrastructure/partner-api.md): limits, the usage table and the 30-day page
