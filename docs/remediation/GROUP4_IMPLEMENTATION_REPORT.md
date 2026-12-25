# Group 4 Implementation Report — ISS-06 Reporting Parity

**Repository:** `d:\Projects\Pump_Automation\Clients\Mitali_Service_Station`  
**Branch:** `main`  
**Date:** 2026-12-24  
**Scope:** ISS-06 — Phase 5.4 Reporting Parity (`DashboardViewModel`, `DashboardView.xaml`, `FinancialPipelineIntegrationTests.cs`, `Group4ReportingParityTests.cs`)  
**Status:** Automated implementation, build, and targeted regression tests complete. Manual WPF validation pending (`Rishi`).

---

## 1. Executive Summary

Group 4 implements **ISS-06 (Reporting Parity)** by aligning `DashboardViewModel` and `DashboardView.xaml` with PyroSync's canonical reporting and financial pipeline (`ReportService`, `ShiftAggregationService`, `ReportReconciliationHelper`, `DsmEntryCalculationBuilder`, `DsmCalculationService`, `ShiftCycleService`, `SettlementWindowResolver`, and `DebtorRepaymentAccountingHelper`).

Previously, `DashboardViewModel.LoadDataAsync()` bypassed `ReportService` with an ad-hoc entry loop that dropped Shift C (`NightShift = null`), duplicated connected master/slave entries, omitted key `DsmEntryDto` fields, accumulated `TotalCreditorsToday` across reloads, mixed shift-level expenses into `TodayCollection`, omitted `Cash3`/QR/TID-OTP/dynamic collections, hardcoded `ShiftCLitres = 0` in AGS, and double-expanded repository date boundaries via `EndDate.AddDays(1)`.

All eight confirmed Group 4 defects (`G4-01` through `G4-08`) have been resolved strictly within the approved ISS-06 boundary and verified against **24 new focused parity tests** plus **canonical financial/reporting suites**, while preserving all pre-existing uncommitted work, SQLite schemas/migrations, Supabase, DSM PWA, `DsmPerformanceViewModel`, and `OwnerCalculationService`.

---

## 2. G4 Findings & Resolution Summary

| Finding | Severity | Resolution Summary | Status |
|---|---|---|---|
| **G4-01 — Shift C Omission & Raw String Matching** | HIGH | Replaced A/B-only branching with `IShiftCycleService.NormalizeShiftType` + `BuildShiftSummary(...)` delegating to `ReportService.CalculateShiftReport` for shifts `A`, `B`, and `C`. `NightShift` returns `null` when Shift C has no data rather than inventing a record. | Resolved |
| **G4-02 — Unmerged Connected Master/Slave Pump Entries** | HIGH | `LoadDataAsync()` now delegates day/shift reporting to `ReportService` (which invokes `ReportService.MergeConnectedPumpEntries`) and builds entry-level mismatch alerts directly from `ReportService.MergeConnectedPumpEntries(entries)` + `DsmEntryCalculationBuilder.FromEntryGroup(...)`. | Resolved |
| **G4-03 — Incomplete Manual `DsmEntryDto` Mapping** | HIGH | Replaced manual `new DsmEntryDto { ... }` mapping with `DsmEntryCalculationBuilder.FromEntryGroup(...)`, passing `[Entry:<id>:]` settled debtor repayments, Unified-mode `OilSale`/`DefSale`, `CollectionReduction`, and `DsmPaymentSplitSettings`. | Resolved |
| **G4-04 — Repeated `LoadDataAsync` Accumulation (`TotalCreditorsToday`)** | HIGH | Reset all Dashboard totals, shift summaries (`MorningShift`, `AfternoonShift`, `NightShift`), `TotalCreditorsToday`, cash/digital breakdowns, `TodayDebtorsList`, `Repayments`, and AGS properties up front before loading. Also guarded `OnEndDateChanged` with `_isUpdatingPreset`. | Resolved |
| **G4-05 — Collection & Payment Parity Gaps** | HIGH | Mapped `TodayTotalCash` (`Cash1 + Cash2 + Cash3`), `TodayTotalPhonePe`, card totals, dynamic collections, and `TodayTotalDigital` from canonical `ReportService.CalculateDayReport` (`DsmSummaryRows` & `DsmSummaryTotals`) + `ShiftAggregationService`. | Resolved |
| **G4-06 — Sales, Expenses & Mismatch Parity** | HIGH | Preserved Q1 `TodayTotalSale` (`TotalFuelAmount + effectiveOtherCash + OilDefSalesTotal`), stopped adding shift-level expenses to `TodayCollection`, included `KhandhareEntries` in `TodayTotalExpenses`, and aligned `TodayTotalMismatch` with canonical `dayReport.Difference` (Q2). | Resolved |
| **G4-07 — AGS Shift C Parity & 3-Shift Status** | MEDIUM | Normalized `AgsShiftImport.ShiftType`, included Shift C in per-shift breakdown (`AgsShiftCHsd/MsI/MsII/Total`) and `NozzleDaySummaries` (`ShiftCLitres`, `DayTotal = shiftA + shiftB + shiftC`), ordered shifts `A -> B -> C`, and updated status formatting to 3 shifts/day. | Resolved |
| **G4-08 — Duplicate Date Range Boundary Expansion (`EndDate.AddDays(1)`)** | MEDIUM | Fixed `_dsmEntryRepository.GetEntriesForDateRangeAsync(start, end)` and `_shiftRepository.GetShiftsByDateRangeAsync(start, end)` to pass `(start, end)` directly since `RepositoryImplementations` already queries `< end.AddDays(1)`, while preserving `(start, end.AddDays(1))` for `_repaymentRepo.GetByDateRangeAsync` so D+1 early Shift A repayments attributed by `SettlementWindowResolver` still settle onto date `D`. | Resolved |

---

## 3. Files Changed and Rationale

| File | Change Type | Rationale |
|---|---|---|
| `src/FuelPro.UI/ViewModels/DashboardViewModel.cs` | Modified (pre-existing + Group 4) | Core ISS-06 remediation: upfront idempotency resets, `_isUpdatingPreset` guard in `OnEndDateChanged`, canonical `ReportService.CalculateDayReport` / `CalculateShiftReport` delegation, Shift C support (`NightShift`), `MergeConnectedPumpEntries` + `DsmEntryCalculationBuilder`, Q1/Q2 sales & mismatch alignment, date boundary fix, and AGS Shift C parity. |
| `src/FuelPro.UI/Views/DashboardView.xaml` | Modified (Group 4) | Updated Shift Breakdown `UniformGrid` from `Columns="2"` (also fixing a pre-existing malformed `</UniformGrid>mGrid>` closing tag) to `Columns="3"`, labeled Shift B as `Shift B — Day`, added `Shift C — Night` card bound to `NightShift` with a `{x:Null}` empty-state `DataTrigger`, and added `Shift C (L)` (`ShiftCLitres`) column to the AGS `NozzleDaySummaries` `DataGrid`. |
| `tests/FuelPro.Tests/FinancialPipelineIntegrationTests.cs` | Modified (Group 4) | Updated line 301 assertion from stale `Assert.Equal(50, dashboardVm.TodayTotalMismatch)` to `Assert.Equal(-1250, dashboardVm.TodayTotalMismatch)` per Approved Decision Q2 so `DashboardViewModel` matches canonical `dayTotalVm.Difference` (`dayReport.Difference`). |
| `tests/FuelPro.Tests/Group4ReportingParityTests.cs` | Created (Group 4) | Added 24 automated unit/integration parity tests covering all 20 required scenarios (`Scenario01` through `Scenario20`) on isolated temporary SQLite databases. |
| `docs/remediation/GROUP4_IMPLEMENTATION_REPORT.md` | Created (Group 4) | Required Group 4 implementation report deliverable. |

---

## 4. Canonical Services Reused

No canonical calculation service was rewritten or refactored in Group 4. `DashboardViewModel` now reuses:

- `IReportService` / `ReportService` (`CalculateDayReport`, `CalculateShiftReport`, `MergeConnectedPumpEntries`)
- `ShiftAggregationService` (via `ReportService` for `DsmSummaryRows`, `DsmSummaryTotals`, TID/OTP, QR payments, `Cash3`, `DynamicCollectionsTotal`)
- `ReportReconciliationHelper` (via `ReportService` for day/shift reconciliation and `Difference`)
- `DsmEntryCalculationBuilder` (`FromEntryGroup`) and `IDsmCalculationService` / `DsmCalculationService` (`Calculate`)
- `IShiftCycleService` / `ShiftCycleService` (`NormalizeShiftType`)
- `SettlementWindowResolver` (`Classify`)
- `DebtorRepaymentAccountingHelper` (`IsDsmCollectedRepayment`)
- `IFeatureToggleService` (`IsFeatureEnabled("UnifiedDsmEntryEnabled", false)`)

---

## 5. Financial Definitions Preserved

1. **Q1 — `TodayTotalSale` (Gross Sales):**
   Preserved as `dayReport.TotalFuelAmount + effectiveOtherCash + dayReport.OilDefSalesTotal` (Gross meter fuel sales + other cash + legacy Oil/DEF sales), matching the Owner Dashboard gross-sales card rather than replacing it with net DSR customer fuel sales.
2. **Q2 — `TodayTotalMismatch`:**
   Aligned strictly to canonical `dayReport.Difference` from `ReportService.CalculateDayReport` (`ActualCollection - ExpectedCollection` with canonical reconciliation semantics), matching `DayTotalViewModel.Difference` without a separate Dashboard-only mismatch formula.
3. **DSR Customer Sales vs. Testing Sales:**
   Testing litres/amounts remain excluded from expected customer collection inside canonical `ReportService` / `DsmCalculationService` calculations, while gross fuel meter sales retain their Q1 definition.

---

## 6. Shift C Behavior

- `LoadDataAsync()` queries shifts across normalized `"A"`, `"B"`, and `"C"` shift types via `IShiftCycleService.NormalizeShiftType` (handling variants such as `"a"`, `"I"`, `"II"`, `"III"`, `"Shift C"`).
- `NightShift` is populated via `BuildShiftSummary(..., "C", returnNullWhenEmpty: true)` calling `reportService.CalculateShiftReport(...)`.
- When a station operates only Shifts A and B (or no Shift C shifts/entries/other-cash/expenses exist for the selected date range), `NightShift` remains `null` rather than fabricating an empty summary DTO.
- In `DashboardView.xaml`, the `Shift C — Night` card uses `DataTrigger` bindings on `{Binding NightShift}` (`Value="{x:Null}"`) to display `"No entries recorded for Shift C"` when `NightShift` is `null` and hide the metric grid cleanly.

---

## 7. Connected-Pump Aggregation Behavior

- Day and shift aggregations run through `ReportService`, which applies `ReportService.MergeConnectedPumpEntries(...)` and `ShiftAggregationService.BuildDsmSummaryRows(...)`.
- Entry-group pending mismatch alerts (`PendingMismatchCount`) iterate over `ReportService.MergeConnectedPumpEntries(entries)` instead of raw unmerged `DsmEntry` rows, passing each merged entry through `DsmEntryCalculationBuilder.FromEntryGroup(...)` and `_dsmCalculationService.Calculate(dto)`.
- Master and slave pairs connected via `ConnectedPumpId` / `ReconciledToPumpId` / `ReconciledToPumpGuid` are therefore reconciled once rather than double-counted in sales, collections, or mismatch alert badges.

---

## 8. Collection and Digital-Payment Parity

- Cash breakdown is sourced directly from `dayReport`:
  - `TodayTotalBankCash = dayReport.Cash1.GrandTotal`
  - `TodayTotalCashInHand = dayReport.Cash2.GrandTotal + dayReport.Cash3.GrandTotal`
  - `TodayTotalCash = TodayTotalBankCash + TodayTotalCashInHand`
- Digital payments are sourced from canonical `DsmSummaryRows` / `DsmSummaryTotals` produced by `ShiftAggregationService`:
  - `TodayTotalPhonePe = summaryRows.Sum(r => Math.Max(r.PhonePe, r.PhonePeTotal))` (covering TID/OTP items, `DsmQrPayments`, Shift A `PhonePeMorning`/`PhonePeNight`, and Shift B/C `PhonePeDay` slots)
  - `TodayTotalPhonePeCardMorning = summaryTotals.PhonePeCardMorning + summaryTotals.PhonePeCardDay`
  - `TodayTotalPhonePeCardNight = summaryTotals.PhonePeCardNight`
  - `TodayTotalCreditCard = summaryTotals.CreditCardPureTotal + summaryTotals.PineLabsCard`
  - `TodayTotalPetroCard = summaryTotals.PetroCardTotal`
  - `TodayTotalDigital = TodayTotalPhonePe + summaryTotals.PhonePeCardTotal + summaryTotals.CreditCardPureTotal + summaryTotals.PetroCardTotal + summaryTotals.DynamicCollectionsTotal`
- `TodayCollection` comes directly from `dayReport.ActualCollection`.
- Pending mismatch DTO calculation passes `Unified` `OilSale`, `DefSale`, `CollectionReduction`, itemized/TID collections, dynamic collections, and `[Entry:<id>:]` settled debtor repayments via `DsmEntryCalculationBuilder.FromEntryGroup(...)`.

---

## 9. Expense and Mismatch Behavior

- **Expenses:** Shift-level `Expense` records (`IsShiftLevel`) are no longer added into `TodayCollection`. `TodayTotalExpenses` equals `dayReport.ExpensesTotal + (dayReport.KhandhareEntries?.Sum(k => k.Amount) ?? 0)`, ensuring entry-level expenses and `KhandharePetroleumEntries` are included without duplicating shift-level items into collection.
- **Mismatch:** `TodayTotalMismatch` is assigned directly from `dayReport.Difference`. `PendingMismatchCount` counts merged entry groups where `calc.Mismatch > 0.01m`, falling back to `1` if `Math.Abs(TodayTotalMismatch) > 0.01` and no individual group exceeded threshold.

---

## 10. AGS Changes

In `LoadAgsDataAsync()` and `DashboardView.xaml`:

- Added full upfront resets for `AgsShiftA/B/CImported`, `AgsShiftA/B/CTime`, `AgsShiftsImported`, `AgsAllShiftsImported`, `AgsDay*`, tank stock levels, per-shift totals (`AgsShiftA/B/C*`), and `NozzleDaySummaries` (so empty dates clear stale values completely).
- Normalized `AgsShiftImport.ShiftType` via `shiftCycleService.NormalizeShiftType`.
- Ordered shifts deterministically by `ImportDate` and `A -> B -> C` (`GetAgsShiftOrder`) so opening stock comes from the earliest shift and closing stock comes from the latest shift (including Shift C).
- Populated `AgsShiftCHsd`, `AgsShiftCMsI`, `AgsShiftCMsII`, and `AgsShiftCTotal` from Shift C `AgsShiftImport` readings.
- Populated `ShiftCLitres` on each `NozzleDaySummaryRow` and set `DayTotal = shiftA + shiftB + shiftC`.
- Updated `AgsStatusLabel` to report 3 expected shifts per day (`{count}/3 shifts imported (partial)` / `All 3 shifts imported` for single day, and `totalDays * 3` for multi-day ranges).
- Exposed `Shift C (L)` (`Binding="{Binding ShiftCLitres, StringFormat=N2}"`) in `DashboardView.xaml`'s AGS `DataGrid`.

---

## 11. Date-Boundary Correction

- `_dsmEntryRepository.GetEntriesForDateRangeAsync(start, end)` and `_shiftRepository.GetShiftsByDateRangeAsync(start, end)` previously passed `(StartDate, EndDate.AddDays(1))` even though `RepositoryImplementations` already queries `< end.Date.AddDays(1)`. They now pass `(start, end)` and enforce explicit `ShiftDate.Date >= start && ShiftDate.Date <= end` filtering.
- `_repaymentRepo.GetByDateRangeAsync(start, end.AddDays(1))` retains `end.AddDays(1)` so customer repayments recorded on early Shift A of `D+1` that attribute back to business day `D` via `SettlementWindowResolver.Classify(r)` are included in canonical day reporting while non-attributable `D+1` records are excluded.
- `OnEndDateChanged` wraps `SelectedDate = value; SelectedPreset = "Custom";` in `_isUpdatingPreset = true/false` so switching `EndDate` for multi-day ranges does not overwrite `StartDate`.

---

## 12. Regression Tests and Actual Results

### Group 4 New Test Suite (`tests/FuelPro.Tests/Group4ReportingParityTests.cs`)

Covers all 20 required scenarios (24 total test cases: 19 `[Fact]` + 5 `[Theory]` data rows) on isolated temporary SQLite databases under `[Collection("AppServicesSequential")]`:

1. `Scenario01_ShiftA_B_And_C_Inclusion_UpdatesShiftSummariesAndDayTotals` — Shift A, B, and C inclusion.
2. `Scenario02_ShiftTypeNormalization_HandlesAliasesAndCaseInsensitivity` (`"a"/"b"/"Shift C"` and `"I"/"II"/"III"`) — Shift type normalization.
3. `Scenario03_MissingShiftC_LeavesNightShiftNullWithoutInventedData` — Missing Shift C behavior (`NightShift == null`).
4. `Scenario04_ConnectedMasterSlaveAggregation_PreventsDoubleCountingAndDuplicateAlerts` — Connected master/slave aggregation.
5. `Scenario05_CompleteFinancialDtoMapping_AgreesWithDsmEntryCalculationBuilder` — Complete financial DTO mapping parity.
6. `Scenario06_CollectionReduction_MatchesReportServiceDayReport` — Collection reduction handling.
7. `Scenario07_SettledDebtorRepayment_MatchesLegacyOffsetAndUnifiedRepaymentWindow` — Settled debtor repayment handling (legacy + Unified + D+1 Shift A settlement).
8. `Scenario08_OilDefAndProductSales_HandlesLegacyLogsAndUnifiedMode` — Oil, DEF, and product sales handling.
9. `Scenario09_RepeatedLoadDataAsync_IsStrictlyIdempotent` — Repeated `LoadDataAsync` idempotency.
10. `Scenario10_TotalCreditorsToday_ResetsOnReloadAndEmptyDateSwitch` — `TotalCreditorsToday` reset across reloads and empty dates.
11. `Scenario11_TidOtpItemizedCollections_AggregatesWhenScalarsAreZero` — TID/OTP itemized collections.
12. `Scenario12_QrPaymentAggregation_IncludesQrInPhonePeDigitalAndShiftTotals` — QR payment aggregation.
13. `Scenario13_PhonePeDayAndShiftCDigitalPayments_AggregateCorrectly` — `PhonePeDay` and Shift C digital payment handling.
14. `Scenario14_Cash3AndDynamicPayments_AggregateIntoCashDigitalAndCollection` — `Cash3` and dynamic payment breakdowns.
15. `Scenario15_GrossSalesVsTestingSales_PreservesGrossSaleAndExcludesTestingFromCollection` — Gross sales vs. testing sales.
16. `Scenario16_KhandharePetroleumAndShiftLevelExpenses_MatchCanonicalRules` — `KhandharePetroleumEntries` and shift-level expense isolation.
17. `Scenario17_CanonicalMismatchParity_MatchesReportServiceAndOwnerDashboard` (`cashCollected: 1000`, `850`, `1120`) — Canonical mismatch parity.
18. `Scenario18_AgsShiftCLitres_PopulatesShiftCTotalsNozzleRowsAndClosingStock` — AGS Shift C litres & closing stock ordering.
19. `Scenario19_AgsStatusFormatting_HandlesFullPartialMultiDayAndEmptyReset` — AGS status formatting (1/3, 3/3, multi-day, empty reset).
20. `Scenario20_DateRangeBoundaries_ExcludesDPlus1OperationalDataAcrossMonthAndYearEnd` (`2026-01-31` and `2026-12-31`) — Month-end & year-end boundaries.

### Executed Test Commands & Exact Observed Results

| Scope | Command / Task | Passed | Failed | Skipped | Total | Status |
|---|---|---|---|---|---|---|
| **Group 4 Suite** | `dotnet test tests/FuelPro.Tests/FuelPro.Tests.csproj --no-build --filter "FullyQualifiedName~Group4ReportingParityTests" --verbosity normal` | **24** | **0** | **0** | **24** | Automated Passed |
| **Financial Pipeline Integration** | `dotnet test tests/FuelPro.Tests/FuelPro.Tests.csproj --no-build --filter "FullyQualifiedName~FinancialPipelineIntegrationTests"` | **16** | **0** | **0** | **16** | Automated Passed |
| **Canonical Reporting & DSM Mode** | `dotnet test tests/FuelPro.Tests/FuelPro.Tests.csproj --no-build --filter "FullyQualifiedName~UnifiedDsmEntryModeTests\|FullyQualifiedName~UnifiedDsmReconciliationAndRepaymentTests\|FullyQualifiedName~ReportServiceTests\|FullyQualifiedName~Phase217UiConsistencyAndShiftCTests"` | **62** | **0** | **0** | **62** | Automated Passed |
| **Combined 9-Suite Run** (`task-722`) | 9 suites combined (`Group4ReportingParityTests`, `FinancialPipelineIntegrationTests`, `DashboardValidationTest`, `DsmEntryPipelineTests`, `UnifiedDsmEntryModeTests`, `UnifiedDsmReconciliationAndRepaymentTests`, `ReportServiceTests`, `Phase217UiConsistencyAndShiftCTests`, `ConnectedPumpsReconciliationTests`) | **128** | **2** *(pre-existing, unrelated)* | **1** *(intentional skip)* | **131** | See Note Below |

**Details on the 2 Failed and 1 Skipped tests in the combined 9-suite run (`task-722`):**
- **Skipped (1):** `FuelPro.Tests.DashboardValidationTest.Run_DashboardAndProfitLossValidation` — explicitly attributed `[Fact(Skip = "Live Supabase backend integration test")]` in `tests/FuelPro.Tests/DashboardValidationTest.cs:37`.
- **Pre-existing Failure 1 (unrelated to Group 4):** `FuelPro.Tests.ConnectedPumpsReconciliationTests.Test2_Shift45_TotalDsmShort_Equals_1235_44` (`Expected: 1235.44`, `Actual: 7.19` at `ConnectedPumpsReconciliationTests.cs:261`). This test invokes `ReportService.CalculateShiftReport(...)` directly and never instantiates `DashboardViewModel` or `DashboardView`. `ReportService.cs` contains pre-existing uncommitted modifications (not modified in Group 4).
- **Pre-existing Failure 2 (unrelated to Group 4):** `FuelPro.Tests.DsmEntryPipelineTests.Verify_DsmEntry_EditEntry_Reopen_And_Save_Preserves_Reconciliation_And_Otp_Transactions` (`Expected: 7163`, `Actual: 7100` on `vm.FinalAdjusted` in `DsmEntryViewModel` at `DsmEntryPipelineTests.cs:1132`). `DsmEntryViewModel.cs` contains pre-existing uncommitted modifications and was not touched in Group 4.
- **Not Executed:** Full unconstrained solution-wide test suite outside the 9 targeted reporting/financial/DSM suites, and live/manual WPF application execution.

---

## 13. Build Results

- **Command:** `dotnet build FuelPro.sln --no-restore --verbosity minimal`
- **Outcome:** **Build succeeded — `0 Error(s)`**, `3 Warning(s)` (all 3 are pre-existing NuGet TFM compatibility warnings for `System.Security.Cryptography.ProtectedData 11.0.0` on `net8.0`/`net8.0-windows` in `FuelPro.UI`, `FuelPro.Sync`, and `FuelPro.Tests`).
- **XAML Compilation:** `DashboardView.xaml` compiled cleanly into `FuelPro.UI.dll` during solution build; runtime XAML binding evaluation requires manual WPF launch verification.

---

## 14. Remaining Limitations & Out-of-Scope Notes

1. **Navigation Reachability (`MainWindow.xaml` / `MainWindowViewModel.cs`):**
   As identified in `GROUP4_INVESTIGATION.md` and preserved per Decision Q3, `DashboardViewModel` is registered in DI (`App.xaml.cs:1667`), but `MainWindow.xaml` and `MainWindowViewModel.cs` do not currently define a navigation button, route, or `<DataTemplate DataType="{x:Type vm:DashboardViewModel}">` to open `DashboardView` from the main shell. No navigation changes were introduced in Group 4.
2. **Sibling Workstream Left Untouched (Per Decision Q4):**
   `DsmPerformanceViewModel` and `OwnerCalculationService` remain unchanged for a separate future reporting-parity group (`ISS-06` sibling scope).
3. **Canonical Observations Outside Group 4 Scope (Left Untouched):**
   - `ReportService.CalculateDayReport` (`CollectionBreakdown`) only emits a `"PhonePe Card"` breakdown line when `PHONEPE_CARD` exists in `CollectionTypes`; databases initialized without seeding `CollectionTypes` therefore reflect `PhonePeCard` inside `DsmSummaryTotals` but not in `dayReport.ActualCollection`, while `OwnerDashboardViewModel` overrides `TodayTotalMismatch` to `-dayReport.TotalDsmShort` when `Difference < -0.01` whereas `DashboardViewModel` preserves `dayReport.Difference` directly per Q2.
   - `ShiftAggregationService` Shift A branch stores `PhonePeDay` into `finalPh` (`ph + qrSum`) with `finalPhD = 0`, which causes `DsmSummaryRowDto.PhonePeTotal` inside `ReportService.CalculateDayReport` to report `PhonePeMorning + PhonePeNight` while `SummaryRow.PhonePe` holds the full amount (`DashboardViewModel.TodayTotalPhonePe` uses `Math.Max(r.PhonePe, r.PhonePeTotal)`).
4. **Manual Verification Status:** Manual WPF UI verification has **not** been executed in this environment and remains **Pending** (`Rishi`).

---

## 15. Manual WPF Verification Steps (For Founder / Developer)

1. Temporarily wire or invoke `DashboardView` / `DashboardViewModel` in a local debug run (since `MainWindow.xaml` does not expose a navigation route to `DashboardView` yet), or inspect it in a test harness window against a **disposable clone** of a production database.
2. **3-Shift Breakdown Cards (`DashboardView.xaml`):**
   - Open a business date containing Shifts A, B, and C: confirm `UniformGrid Columns="3"` renders `Shift A — Morning`, `Shift B — Day`, and `Shift C — Night` cleanly without clipping or broken bindings.
   - Open a business date with only Shifts A and B: confirm `Shift C — Night` displays `"No entries recorded for Shift C"` and hides the grid cleanly.
3. **KPI Cards & Summary Parity:**
   - Compare `Today's Gross Sales`, `Litres`, `Actual Collection`, `Mismatch`, `Total Cash`, `Digital Payments`, `Expenses`, and `Creditors` on `DashboardView` against the `Day Total` report for single-day and multi-day ranges (`Custom`, month-end, year-end).
   - Trigger `Refresh` multiple times on the same date and verify `TotalCreditorsToday`, digital totals, and `Debtors` list counts remain identical.
4. **AGS Section & Nozzle DataGrid:**
   - Inspect an imported date with 3 AGS shifts and verify `AgsStatusLabel` (`All 3 shifts imported` / `X/3 shifts imported (partial)`), Shift C fuel breakdown figures, closing stock from Shift C, and the new `Shift C (L)` column in `NozzleDaySummaries`.

---

## 16. Final Git Status & Preservation Confirmation

- **Group 4 Modified Tracked Files:**
  - `src/FuelPro.UI/ViewModels/DashboardViewModel.cs`
  - `src/FuelPro.UI/Views/DashboardView.xaml`
  - `tests/FuelPro.Tests/FinancialPipelineIntegrationTests.cs`
- **Group 4 Untracked Files Added:**
  - `tests/FuelPro.Tests/Group4ReportingParityTests.cs`
  - `docs/remediation/GROUP4_IMPLEMENTATION_REPORT.md`
- **Preservation Confirmation:**
  - No `git reset`, `git checkout`, `git clean`, `git stash`, or `git commit` was executed.
  - All pre-existing baseline modified and untracked files (including `ReportService.cs`, `DsmEntryViewModel.cs`, `MainWindowViewModel.cs`, `DsmPerformanceViewModel`, `OwnerCalculationService`, EF historical migrations, `src/dsm-pwa`, `supabase/`, and `installer.iss`) were preserved intact.
  - Zero database schema changes, zero production database operations, zero installer builds, and zero deployments were performed.
  - Stopped cleanly after Group 4 (`ISS-06`); Group 5 has not been started.
