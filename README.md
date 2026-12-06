# Quantower native signal-engine research

A C# research-to-demo bridge: portable signal models, persistent causal learning state, VXN snapshots and a separate Quantower order adapter.

## Architecture
`Models.cs` → numerical indicators, frozen model schema and selectors.
`SignalEngine.cs` → Impulse / VXN / Vault / Overnight decisions.
`DailyVxn.cs` → prior-day VXN date validation.
`QuantowerRuntime.cs` → platform integration, account/instrument gates and order handling.
CAD and M6E modules live in `adapters/`.

## Build portable core and run synthetic checks
Requires .NET 10; no broker SDK or account:
```bash
dotnet run --project CoreChecks.csproj
```
The Quantower adapter is separately built on Windows with an independently installed platform SDK:
```powershell
dotnet build QuantowerAdapter.csproj -p:QuantowerSdkPath="C:\path\to\TradingPlatform.BusinessLayer.dll"
```
No platform binaries, raw ticks, account configuration or live credentials are distributed. Frozen model/learning assets are intentionally omitted; this source release is **not a turnkey trained trading system**. Supply privately regenerated assets matching the documented schema. Tests do not submit orders.

## Startup incident and fix
An Overnight instance started late could select a later signal even though the first eligible signal had already occurred. The correction records the first eligible timestamp per date during warm-up, persists it and disables late replacement entries. Rejected first entries also consume that day's opportunity. See `docs/startup_incident.md`.

## Historical private-fixture parity evidence
The local verification report recorded 812 probability comparisons (max absolute error 3.33e-16), 2,223 ADX/ATR values (1.42e-14), 411 adaptive selections and five VXN fold selections. Four sampled replay days covered 6,278,286 unique ticks: 7 impulse, 10 vault, 2 confirmed VXN and 2 overnight signals matched. **These are limited private-fixture comparisons, not full-history/live/OCO certification.** Raw fixtures are not public.

## Safety limitations
A selected account label is not programmatic proof of a demo account. The adapter is provided for source review and controlled demo experimentation only. Protective-order acknowledgement, disconnect recovery, partial fills, broker-specific OCO and account limits require separate verification. Never infer safety from successful compilation. Default order flags are disabled in this public edition; do not enable them without a complete independent review.

## Evidence, not performance promises
See [data provenance and limitations](docs/provenance.md). Results are backtests, not audited live returns. The public runnable commands reproduce derived-output analytics or synthetic checks, not the entire licensed-data research process.
