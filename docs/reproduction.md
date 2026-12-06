# State and asset schema

FrozenAssets requires Build, Features, Median, Mean, Scale, Coef, Intercept and Multipliers, plus optional ImpulseSeed, VxnSeed, AtrSeed. The adapter validates 29 coefficients and 60 five-minute multipliers. Publishing a model class does not publish a trained model. Seeds are outcome-history state, not interchangeable with future data.

DailyVxnSnapshot uses ForDate, CloseDate, Close, UpdatedUtc and Source. CloseDate must be strictly before ForDate, with a maximum five-calendar-day gap; the caller still needs an actual exchange-calendar check. A timestamp/date check is not proof of vendor correctness.

LearningState persists Impulse/Vxn/Atr histories, Ghosts, LastIntent, EntriesByDate and FirstOvernightSignalByDate. Retain state across restarts to avoid repeated signals. Never seed it with outcomes not known at startup.

Native core supports four MNQ signal kinds. Separate CAD and M6E adapter source is supplied for review; the main QuantowerAdapter project intentionally does not compile these auxiliary modules. Install SDK and design an independent build for them. None of the public checks routes orders. Platform/account protection validation remains outstanding.
