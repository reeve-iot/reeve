# Utility resources

Track energy and resource consumption and **estimate** cost. Users map numeric device properties to named **meters**,
then configure **tariff plans** whose formulas are evaluated against historical telemetry. Supported types:
electricity, gas, water, sewage and heat.

The result is an estimate, good for finding the big consumers and for following a trend. Your supplier's invoice will
differ from it.

## You enter the prices

Reeve is not tied to a country or a provider: a tariff plan holds the prices and fees you type in from your own
contract. Every price is used exactly as entered, whatever it represents, so decide once whether you enter prices with or
without tax and stay with it. Weekend, seasonal and holiday prices are written as day-of-week and date-range rules
([scheduled coefficients](#scheduled-coefficients)).

## Meters

A meter binds one device property to a named measurement point, carrying a utility type, a unit, a measurement kind,
an optional room, an optional parent, an include-in-calculations toggle, and notes.

When the property is a canonical capability of the device, the meter is a scanned reference of the device model
(`utility-meter` findings, visible with `utility.view`; see [Devices](devices.md)): a removed capability, a changed
kind, a changed unit or a retired device raises a finding that links to the meter's editor. Saving or deleting a meter
runs the scan.

| Measurement kind | Device reports | Usage derived by |
|---|---|---|
| Cumulative counter | A running total | `CounterUse`: each step between consecutive readings, the last reading at or before the window start as baseline, belongs to the bucket of the later reading and windows and buckets are `(from, to]`; a fall to under half the previous reading is a reset and the new reading counts as use, a smaller fall (or exactly half) counts none |
| Delta usage | Consumption since the last sample | Summing deltas |
| Instantaneous power | Current power | Integrating power over time, each reading held until the next one |

Meters form a hierarchy: a meter with a **parent meter** sits behind it. An electricity meter can be marked **Measures
the whole supply** (`measuresWholeSupply` on a meter; on create and update it is optional, and leaving it out means not
marked on create and unchanged on update). The home's electricity is the sum of the marked meters, and without one the
sum of every device that measures electricity, shown as approximate. A marked meter cannot have a parent, be left out of
calculations or be of another utility type, and one device carries one mark. The rule, its incomplete case and the two
routes that answer it, `GET api/utility/meters/main-devices` and `GET api/utility/home-use`, are in
[requirements](requirements.md#energy-and-utilities). A save that would put a meter behind itself or behind one of its
own sub-meters is refused with 400.

| Rule | Detail |
|---|---|
| The recognised unit set is **closed** | Short symbols plus the canonical capability-catalog spellings. Energy normalises to kilowatt-hours, volume to cubic metres. Anything else raises an unsupported-conversion flag and **the meter reports zero**. |
| A cumulative meter's per-bucket usage **includes the last sample before the bucket start** as an anchor | Without it, bucket sums undercount against the whole-window total and single-sample buckets read zero. |
| A power reading **holds until the next one**, across every range, bucket and tariff boundary | A reading is stored only when the value changes, so no new row means the same power. Hours without a reading are measured, not estimated, and raise no flag. |
| The last power reading holds **until now while the device is online**, and until its last report while it is offline | A heater that is still on is counted up to this moment, and nothing is counted for the future. A device is online here while an online source of it still holds a value for the property; once none does, the value ends at the last report of an offline source that holds it, or at the last stored reading. |
| A silence that ended is **billed at the last value** | Reeve does not store when a device was offline. A plug that fell silent at 2000 W and came back twelve hours later with 0 W adds 24 kWh, and the total, which had stopped at its last report, jumps when it comes back. |
| The whole supply is marked deliberately | A home with a meter for the washing machine only and a home with one meter for everything look the same in the data. Nothing is marked without the user, except once by the upgrade: an electricity meter with no parent, included in calculations, with a meter behind it. |
| A meter behind a counted meter is not counted again | Usage is summed over the **counted** meters of a scope: the selected meters without one whose parent, or any meter further up its chain, is selected with the same utility type. A water meter under an electricity meter is therefore counted in the water row. The rule applies within each scope: the whole selection for the widget's total (`estimatedTotalCost`), its time series and a preview, and each row on its own in a breakdown, so a room holding only sub-meters shows their use and a breakdown by meter shows every picked meter, while the total counts the home once. The sub-meters still count towards the whole-home coverage as described below. A preview by device or by room counts the meters included in calculations whose utility type is the tariff's; so does a preview of the whole home, except that an electricity plan follows the rule for the whole home above; a preview of one picked meter counts that meter. |
| A tariff is priced once per scope | The widget evaluates the tariff once for each row and once for the total over the row's or the selection's meters of the tariff's type, as a preview does. A measured-usage variable mapped to a meter resolves among every selected meter of that scope, sub-meters included, so `ev * ev_rate` with `ev` mapped to a charger behind the main meter prices the charger. The time series without a time-of-day value spreads the total variable cost over the buckets by the counted meters' use. |
| Usage is computed in the host, not in SQL, with one exception | The window calculation and `CounterUse` read the samples and compute in C#; the SQL forms measured several times slower. The exception is a power meter with more than 200,000 readings in the range: SQL sums each hour, weighing every reading by the time it held, so the readings are not loaded into memory. |

## Tariffs

A tariff plan has a utility type, name, currency, billing-period start day, and either simple components or an
advanced formula.

| Component type | Applied |
|---|---|
| `PerUsage` | Rate × consumption |
| `PerScheduledUsage` | Rate that varies by time of day — see scheduled coefficients |
| `FixedPerDay` / `FixedPerMonth` / `FixedPerBillingPeriod` | Once per day / month / billing period; a range that covers only part of one is charged that part's share |

An advanced tariff stores **two expressions**, and the split is the point: the **variable-cost** expression is
evaluated once **per time bucket** when a scheduled coefficient is active, and the **fixed-cost** expression exactly
**once per billing period** the range overlaps, weighted by the share of that period's local days the range covers. In
the fixed expression `days_in_period` and `elapsed_days` are both the whole period's local days, so a monthly fee
counts once per whole period and a daily fee written as `daily_fee * days_in_period` counts once per day of the range.
With one combined expression a monthly standing charge would be multiplied by the bucket count. Simple component
mode achieves the same split through the component type.

Any term not proportional to measured usage belongs in the fixed expression. Check this yourself before you save, because
the editor accepts a term in either one.
Every variable detected in either expression must be mapped before the tariff is usable, to a constant, a measured
usage (linked to a meter), a scheduled coefficient, or a billing-period value such as days in period.

| Variable kind (shown as) | Value comes from |
|---|---|
| `Constant` (Fixed value) | The value typed in. |
| `MeasuredUsage` (Measured usage) | The meter picked in the variable dialog, stored as `{"meterId": "<id>"}`. "Every meter in the report" stores no mapping: the variable is the summed usage of the counted meters of the scope (see the meter rules above), on every evaluation path, time-of-day per-unit components included. A mapping that names a meter outside the scope, or no meter at all, counts as 0 with a warning on every path; the dialog shows a mapping that names no meter as "Unreadable mapping" and a mapping to a deleted meter as "A deleted meter". |
| `ScheduledCoefficient` (Time-of-day value) | Its rules, falling back to the default value. |
| `BillingPeriodValue` (Billing period value) | The variable's **name**: `days_in_period` or `elapsed_days`. Any other name counts as 0. In the variable expression they are the local days of the range and the local days from the start of the billing period that holds the range's end to that end; in the fixed expression both are the whole billing period's days. |

A per-unit component picks existing variables: its usage from the measured-usage variables, and its rate from the
fixed-value variables (per unit used) or the time-of-day values and fixed-value variables (per unit used, by time of day,
where a fixed value is priced as usage × value). Its dialog offers those, requires both, and says to add them first when
the plan has none. A variable already stored on the component stays offered when the evaluator still prices it in that
role, so editing only the name never drops it; by time of day, a usage that is not a measured usage is priced at 0 and
is refused.

```
variable:  usage_kwh * energy_rate + usage_kwh * distribution_rate
fixed:     fixed_fee + subscription_fee

gas billed in energy from a volume meter:
variable:  usage_m3 * conversion_factor * gas_rate + usage_m3 * conversion_factor * distribution_rate
```

The gas volume-to-energy conversion factor is an ordinary user-configurable constant. It varies by gas composition and
supplier, so enter the value your supplier uses; Reeve fills in no default. If the meter already
reports energy, drop the factor entirely. Sewage has three configuration modes: equal to water, a separate meter, or
water minus an excluded meter such as garden irrigation.

### Formula language

A small recursive-descent parser evaluates the expression against the tariff's variables. It is separate from
workflow scripting, so a field ordinary users type into exposes no scripting surface. Allowed: `+ - * / ( )` and `min`, `max`, `round`, `ceil`, `floor`, `abs`. Not allowed: loops, user-defined
functions, any scripting engine, reflection, database access, external calls. Evaluation is purely functional — same
expression, same variables, same schedule, same result, no I/O. Division by zero surfaces as a data-quality warning,
not an exception.

## Scheduled coefficients

A scheduled coefficient is a variable whose value depends on time of day, day of week and an optional date range. This
is how time-of-use tariffs are expressed.

| Rule field | Meaning |
|---|---|
| Start / end time | The window. An end earlier than the start crosses midnight. |
| Days of week | Bitmask of the days the rule applies to. |
| Value | The coefficient for that window. |
| Priority | Highest matching priority wins; equal priorities raise a validation warning. |
| Valid from / to | Optional date range, for seasonal rules. |

Every scheduled coefficient needs a default value: no matching rule and no default fails the calculation. The
evaluation range is split at every schedule-change boundary so each bucket uses the correct rate. Fixed cost is
applied once per billing period, never per bucket.

Times of day, days of week and validity dates are read on the wall clock of the home's time zone, as are day, week and
month buckets, billing periods (which start at local midnight of the start day) and the months a monthly fixed cost
counts. A rule from 22:00 to 06:00 therefore covers the same local hours in winter and in summer, and a day bucket on a
daylight-saving change is 23 or 25 hours long. Each day, week or month bucket starts at the same local time as the first
one, counted from it, so a start moved out of a gap returns to its time the next day and a month bucket that started on
the 31st starts on the last day of a shorter month and on the 31st again after it. A wall-clock time that a change skips
moves forward by the length of the gap (02:30 on a spring-forward night becomes 03:30, a skipped midnight becomes
01:00); one that a change repeats falls on its first occurrence. The evaluation range of a time-of-day value is also
split at every local midnight, so a weekday-only rule that runs past midnight stops at the end of its day.
`days_in_period`, `elapsed_days` and a daily fixed cost count local calendar days, so a 23- or 25-hour day counts as
one. A home without a time zone is evaluated in UTC; one whose time zone this host cannot resolve is evaluated in UTC
too and logs `utility.time_zone_unresolved` (at most every 15 minutes per zone). The dashboard utility widget takes its
current and previous month or billing cycle, the end of today and its chart's day labels from the home's time zone, and
from UTC when the home has none or the browser cannot resolve it, so it agrees with the server except for a zone the
browser knows and the server does not. A billing cycle with a tariff plan starts on the plan's billing day, the one the
server bills by; the widget's own start day applies only without a plan. Its end-of-period projection reads the period
up to the end of today and adds the fixed cost of the rest of the period (asked from the server for tomorrow to the
period end), the variable cost the trend of the closed buckets gives every bucket left until the period ends, and for a
bucket still open today (today's day, or today's remaining hours) what the trend gives it beyond its cost so far. The
trend is fitted on closed buckets only, and buckets step by calendar hour, day, week or month in the home's time zone,
so a day with a clock change is one bucket.

## Preview and data quality

**Manual preview** takes typed values per variable — and per time window when a scheduled coefficient is involved —
evaluates the plan's formula and shows the variable, fixed and total cost. It needs a formula, so the plan page offers it
only for a formula plan and says so while none is saved. It asks for no expected invoice amount and shows no
comparison with one.

**Historical preview** takes a tariff, a scope (a meter, a device, a room or the whole home) and a date range, loads real
telemetry, evaluates the plan in either mode, and shows the usage and the estimate with all quality flags. The plan page
runs it for the whole home over the days it asks for, counted in the home's time zone, so a simple-components plan is
previewed this way. When no meter of the plan's utility in the scope counts in calculations, the preview says so in a
warning and reports no unit.

| Flag | Meaning |
|---|---|
| `Ok` | Nothing detected |
| `CounterResetDetected` | A cumulative counter fell to under half its previous reading; the new reading was counted as use since the reset |
| `SparseSamples` | A gap exceeds twice the expected interval. For power only a gap of more than two hours in history read from the hourly aggregate raises it |
| `MissingSamples` | No samples for part of the range |
| `PartialEstimate` | Power integration ran with incomplete coverage: a gap as above, or a single reading that is held for no time |
| `UnsupportedConversion` | The source unit cannot be normalised |

With a time-of-day value every window of the range is checked on its own. A window that has not begun raises no flag,
because no reading can be there yet: a range until the end of today does not warn about tonight's rate. A window that
has begun, the running one included, raises its flags as usual. The cost is the same either way.

Without chosen meters, devices or rooms, the electricity figures of the Utilities widget are the whole home's: its
total, the Electricity row, the time series and the priced usage. The aggregation then states `scope.basis` and
`scope.silentMeters`, the preview of an electricity plan for the whole home states `basis` and `silentMeters`, and both
screens print that the result is approximate or incomplete. Rows by room, device or meter keep their own scope. A widget
with chosen meters counts those, and `scope.basis` is null.

With a main meter the dashboard shows main, measured, unassigned (main minus measured) and a coverage percentage. For
the whole home's electricity the main meters are the marked ones that read, and for every other selection it is the one
meter without a parent. Measured is what the meters directly behind them read; one without a reading in the range, or
left out of calculations, is replaced by the meters directly behind it. With no meter behind a main one there is no
unassigned or coverage figure.

The Utilities dashboard widget shows costs in the bound tariff's currency, or the home's when it has no tariff, and
as plain numbers when neither has one. Its currency field is an optional override that only labels the amounts, since
nothing is converted. A stored `USD` is not applied over a tariff or home in another currency.

A new tariff plan starts in the home's currency, and with none set the currency field starts empty and must be
filled; no currency is assumed.

## API

Read, preview and aggregation endpoints require the utility-view permission; create, update and delete require
utility-manage. Meter data is filtered by per-device hidden overrides and the base view permission, not by device time
windows.

| Resource | Endpoints |
|---|---|
| Meters | `GET/POST api/utility/meters`, `GET/PUT/DELETE api/utility/meters/{id}`, `GET api/utility/meters/available-properties`, `GET api/utility/meters/main-devices` |
| Home use | `GET api/utility/home-use?fromUtc=&toUtc=` (any signed-in user; figures follow device access) |
| Tariff plans | `GET/POST api/utility/tariffs`, `GET/PUT/DELETE api/utility/tariffs/{id}`, `POST api/utility/tariffs/{id}/duplicate` |
| Variables and rules | `GET api/utility/tariffs/{id}/variables`, `PUT api/utility/tariffs/{id}/variables` (create), `PUT/DELETE …/variables/{varId}`, `POST …/variables/{varId}/rules`, `PUT/DELETE …/variables/{varId}/rules/{ruleId}` |
| Formula and components | `GET/PUT api/utility/tariffs/{id}/formula`, `POST api/utility/tariffs/validate-formula`, `GET/POST api/utility/tariffs/{id}/components`, `PUT/DELETE …/components/{compId}` |
| Preview | `POST api/utility/preview/manual`, `POST api/utility/preview/historical` |
| Aggregation | `POST api/utility/aggregation` |

**An aggregation or historical preview range must be non-empty and at most 1,830 days long** (a little over the five
years the hourly aggregate keeps), with or without a granularity; a longer, empty or reversed range is refused with 400.
Aggregation is also capped at one hundred thousand buckets per request. A request whose client goes away stops at
the next bucket or tariff-schedule window instead of running to the end.

History older than a meter's oldest raw reading (raw telemetry is kept 90 days by default, the hourly aggregate five
years) is read from the hourly aggregate, for every meter kind. A counter or delta meter whose raw readings in the
range number more than 200,000 (counted from the hourly aggregate) is read from the aggregate for the whole range, and
only the part before the first and after the last aggregated hour is read raw. Either way, an aggregated hour stands
for:

| Meter kind | One aggregated UTC hour | At a range, bucket or tariff boundary inside the hour |
|---|---|---|
| Cumulative counter | Its highest reading, taken at the end of the hour | The hour's use goes wholly to the side the hour ends in |
| Delta usage | The sum of its deltas | The whole sum goes to the side the hour ends in |
| Instantaneous power | Its average, held as constant power over the hour | Each side gets the energy of its share of the hour |

A power meter reads the aggregate only for hours whose raw readings are gone. With more than 200,000 raw readings the
database sums each hour from them, weighing every reading by the time it held, and each side of a boundary inside the
hour gets its share of the time. Once the raw readings are gone, the last value of an hour is not known, and the power is
taken to run in a straight line from one hour's average to the next. A total of a period older than 90 days is therefore
a rougher estimate than the one shown while its raw readings were kept, and it can differ from it. A power value whose
last stored change is older than the raw telemetry is not known either: nothing is counted until the next stored
reading, and a period without any reads as 0 with `MissingSamples`.

The aggregate's average is per reading, not weighted by time, so a sensor that reports irregularly within an hour, or
once near its end, weighs that hour by those readings. A counter reset inside an hour is not seen as a reset: the hour's
highest reading comes from before the reset, and the fall to the next hour's reading is treated like any other fall
between two readings (more than half is a reset, less is counted as no use).

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| A meter reads zero forever | Its unit string is outside the recognised set and cannot be normalised. |
| A power meter's total jumped when a device came back | The last value before the silence was counted for the whole silence. See [the meter rules](#meters). |
| A power meter's total fell although the device is online | The device stopped reporting the property the meter reads, for example after a firmware or model change. The last value then ends at its last stored reading instead of counting until now. Point the meter at a property the device still reports. |
| Bucket sums do not add up to the whole-window total | The anchor sample before the bucket start is missing from the query. |
| A monthly standing charge appears multiplied | A fixed term was written into the variable expression, which the editor accepts. Move it to the fixed expression. |
| The calculation fails outright | A scheduled coefficient has no default and no rule matched. |
| Two rates fight over the same moment | Two rules share a priority. The validation warning names them. |
| The home's use is too high and called approximate | No meter is marked, so every device is added up, a main meter on top of the plugs it includes. Mark the main meter with **Measures the whole supply**. |
| The home's use is only one device's | The meter of that device is marked as measuring the whole supply. Clear the mark. |
| The dashboard shows no unassigned figure | No main meter has meters behind it. Put the other meters behind the main one, and for electricity mark the main meter. |
| The estimate differs from the invoice | Expected. Sampling gaps, counter resets, rounding, billing-day alignment, unmetered devices, taxes and provider surcharges all diverge. Use this to find major consumers and trends, not to reproduce line items. |

## Metering details

- A WholeHome percentage exists only when a main meter has meters behind it: a marked one for the home's electricity.
- An unmapped tariff variable means per-meter pricing; a mapping that names an absent meter keeps its warning.
- Unsatisfiable validity windows are rejected.
- Asking explicitly for a missing tariff plan answers 404.
- Unit spellings live in one table shared by consumption and the device-model scan, which folds `m³` and `µg/m³` superscripts.
- Consumption and cost reads go to the read replica when one is configured; meters and tariffs are read from the primary.
