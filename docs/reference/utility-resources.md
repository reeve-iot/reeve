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
| Cumulative counter | A running total | `CounterUse`: each step between consecutive readings is used at the time of the later one, and a reading exactly on a boundary closes the period before it; a fall to under half the previous reading is a reset and the new reading counts as use, a smaller fall (or exactly half) counts none; a negative reading is skipped |
| Delta usage | Consumption since the last sample | Summing deltas, each used at the time of its reading |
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
| The recognised unit set is **closed** | Short symbols plus the canonical capability-catalog spellings. Energy normalises to kilowatt-hours, volume to cubic metres. Anything else raises an unsupported-conversion flag. A counter or delta meter then reports the raw values; a power meter whose unit is not a power unit measures nothing, so a main meter in that state counts as silent. |
| A power reading **holds until the next one**, across every range, bucket and tariff boundary | A reading is stored only when the value changes, so no new row means the same power. Hours without a reading are measured, not estimated, and raise no flag. |
| The last power reading holds **until now while the device is online**, and until its last report while it is offline | A heater that is still on is counted up to this moment, and nothing is counted for the future. A device is online here while an online source of it still holds a value for the property; once none does, the value ends at the last report of an offline source that holds it, or at the last stored reading. |
| A silence of up to two days is **counted at the last value** | While a device is silent, the total stops at its last report and the meter's hours from then on are not stored yet. When it returns within two days the whole silence counts at the last value, so a plug that fell silent at 2000 W and came back twelve hours later adds 24 kWh. After two days of silence the hours are closed and the silence counts nothing. The limit applies while hours are being closed; if Reeve itself was off, the last value counts for that time. |
| The whole supply is marked deliberately | A home with a meter for the washing machine only and a home with one meter for everything look the same in the data. Nothing is marked without the user, except once by the upgrade: an electricity meter with no parent, included in calculations, with a meter behind it. |
| A meter behind a counted meter is not counted again | Usage is summed over the **counted** meters of a scope: the selected meters without one whose parent, or any meter further up its chain, is selected with the same utility type. A water meter under an electricity meter is therefore counted in the water row. The rule applies within each scope: the whole selection for the widget's total (`estimatedTotalCost`), its time series and a preview, and each row on its own in a breakdown, so a room holding only sub-meters shows their use and a breakdown by meter shows every picked meter, while the total counts the home once. The sub-meters still count towards the whole-home coverage as described below. A preview by device or by room counts the meters included in calculations whose utility type is the tariff's; so does a preview of the whole home, except that an electricity plan follows the rule for the whole home above; a preview of one picked meter counts that meter. |
| A tariff is priced once per scope | The widget evaluates the tariff once for each row and once for the total over the row's or the selection's meters of the tariff's type, as a preview does. A measured-usage variable mapped to a meter resolves among every selected meter of that scope, sub-meters included, so `ev * ev_rate` with `ev` mapped to a charger behind the main meter prices the charger. The time series without a time-of-day value spreads the total variable cost over the buckets by the counted meters' use. |
| Pages add up stored hours | Aggregation, home use, previews and tariffs read the [stored hours](#stored-hours) and compute only what is not stored yet. All arithmetic runs in the host. |

## Stored hours

Reeve stores one amount per meter and UTC hour: the energy of a power meter, the sum of the deltas of a delta meter and
the sum of the counter steps of a counter meter, with a mark for a counter reset or an estimate. An hour with no stored
amount is one nothing is known about, and a measured zero is stored as zero.

- An hour closes ten minutes after it ends and does not change afterwards. Only what is not stored yet, normally the
  running hour, is computed from raw readings when a page is read.
- A reading that arrives after its hour has closed counts in the first open hour, if it is newer than the last reading
  already counted and at most two days older than that open hour.
- A range, bucket or tariff boundary inside a stored hour divides its amount by time.
- Stored hours are kept for 1825 days. A closed period therefore keeps its total after its raw readings are deleted.
  The exception: changing a meter's device, property, unit or kind fills it anew, and the part older than raw telemetry
  becomes an estimate.
- Deleting a meter deletes its stored hours.

A new meter, and one whose device, property, unit or kind changed, is filled once from what telemetry holds. Until then
its figures read 0 with `HistoryPending`, the home's use has no figure and the electricity figures are not broken down.
A re-pointed meter keeps the hours before the first one its new source has readings for. Changing a meter's source loses
the old source's use since the last closed hour, normally at most about seventy minutes.

The part older than the raw telemetry is an estimate and is marked `PartialEstimate`. A counter takes the highest value
of each aggregated hour at the hour's end and a delta meter the hour's sum, while a power meter takes the hour's average
for the part of the hour its readings cover at their typical spacing and the hour's lowest value for the rest, also
holding that value over hours without readings. In history filled from telemetry, at the upgrade or after a meter's source,
unit or kind changed, a value holds until the next reading, however long the silence.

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
| `MissingSamples` | Nothing is known about any part of the range |
| `PartialEstimate` | Part of the range is older than the readings Reeve keeps, so its usage is an estimate |
| `UnsupportedConversion` | The source unit cannot be normalised. A power meter then has no figure |
| `HistoryPending` | Reeve is still adding up the meter's history; the figures appear in a few minutes, and the home's use has none until then |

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
years the stored hours are kept), with or without a granularity; a longer, empty or reversed range is refused with 400.
Aggregation is also capped at one hundred thousand buckets per request. A request whose client goes away stops at
the next bucket or tariff-schedule window instead of running to the end.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| A power meter reads zero forever | Its unit is not a power unit. |
| A meter reports `HistoryPending` for more than a few minutes | Its history could not be filled. **System status**, tab Cluster, box **Background work** shows the error of the `meter-hours` step. |
| The `meter-hours` step says a meter is closed until a time ahead of the host's clock | The clock ran ahead when the meter's hours were closed, and nothing is counted for the meter until that time. Check the host's clock. To count it again now, save the meter with another unit, wait a minute and set the unit back. This rebuilds the meter's history from telemetry, so hours older than the raw readings become estimates. For a power meter the dialog offers only `W`: type `Wh`, ignore the warning, then set `W` back. The other meters are counted as usual. |
| A power meter's total jumped when a device came back | The device was silent for at most two days, and the last value before the silence was counted for the whole of it. See [the meter rules](#meters). |
| A power meter's total fell although the device is online | The device stopped reporting the property the meter reads, for example after a firmware or model change. The last value then ends at its last stored reading instead of counting until now. Point the meter at a property the device still reports. |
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
