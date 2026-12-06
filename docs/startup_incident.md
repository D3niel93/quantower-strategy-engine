# Overnight late-start incident

Observed failure mode: a strategy initialized after the first eligible session signal could propose an entry on a later candle. That trade did not represent the historical first-signal entry rule.

Correction: capture the first eligible timestamp even during warm-up with decisions disabled; persist it by date; consume the daily opportunity even if the first intent is rejected. Later startup must not manufacture a replacement signal.

Original regression evidence covered two historical dates: starting before the first eligible signal produced one proposal, including a rejected-order case; starting 30 minutes after it produced none. Private tick fixtures are excluded. The public synthetic tests check state and causal primitives, **not that complete two-date replay**.

The source build marker is QR_NATIVE_20261014_FIRST_SIGNAL. A marker alone is not proof that a running platform loaded that binary. Loaded DLL identity, selected demo account and protective orders must be verified separately.
