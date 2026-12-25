# PyroSync — Group 4 Read-Only Investigation (Reporting & Accounting Parity)

**Repository:** `D:\Projects\Pump_Automation\Clients\Mitali_Service_Station`  
**Audit Mode:** Read-Only Investigation (Zero code, schema, migration, Supabase, or DSM PWA files modified)  
**Date:** 2026-12-21  
**Roadmap Reference:** `docs/remediation/ISSUE_REGISTER.md` (`ISS-06` — Phase 5.4 Reporting Parity)  

---

## 1. Executive Summary

Following the acceptance of Groups 1–3 (`INITIAL_AUDIT.md`, `ISS-01`, `ISS-02`, `ISS-03`, `ISS-04`, `ISS-05`), the remaining unresolved Desktop-only workstream defined in `docs/remediation/ISSUE_REGISTER.md` is **Group 4 (`ISS-06`: Phase 5.4 Reporting & Accounting Parity)**. All remaining items (`ISS-07` through `ISS-13`) belong to **Group 5** (Supabase RLS, Portal Identity Foundation, cloud data gaps, telemetry, and remote Auth configuration requiring production/cloud approval).

Read-only inspection of `DashboardViewModel.cs` (`src/FuelPro.UI/ViewModels/DashboardViewModel.cs`), `DashboardView.xaml`, `ReportService.cs`, `DsmCalculationService.cs`, `OwnerDashboardViewModel.cs`, `CollectionSummaryViewModel.cs`, `DsmPerformanceViewModel.cs`, `OwnerCalculationService.cs`, and existing tests (`FinancialPipelineIntegrationTests.cs`, `DashboardValidationTest.cs`, `Phase217UiConsistencyAndShiftCTests.cs`) **confirms multiple calculation and structural defects in `DashboardViewModel`** and identifies a secondary sibling parity gap in `DsmPerformanceViewModel` / `OwnerCalculationService`.

Importantly, the investigation also uncovered **two critical compatibility constraints**:
1. `MainWindow.xaml` / `MainWindowViewModel.cs` do **not** currently navigate to `DashboardView` (the active Owner view uses `OwnerDashboardViewModel`), although `DashboardViewModel` is registered in DI (`App.xaml.cs:1667`), bound to `DashboardView.xaml`, and directly instantiated in multiple integration test suites (`FinancialPipelineIntegrationTests`, `DsmEntryPipelineTests`, `UnifiedDsmEntryModeTests`, `Phase217UiConsistencyAndShiftCTests`).
2. `FinancialPipelineIntegrationTests.cs` (`lines 258-303`) currently asserts specific legacy values on `DashboardViewModel.TodayTotalSale` (Gross `3000` before testing subtraction) and `TodayTotalMismatch` (`+50`, ignoring `-1050` DSM Short), alongside `OwnerDashboardViewModel.TodayTotalMismatch` (`-1050`) and `DayTotalViewModel.Difference` (`-1250`). Any semantic change to `TodayTotalSale` or `TodayTotalMismatch` requires explicit founder decision before implementation.

---

## 2. Confirmed Group 4 Scope

### 2.1 Status of Remediation Issues After Groups 1–3
- **Completed & Accepted:** `ISS-01`, `ISS-02` (Group 2), `ISS-03`, `ISS-04`, `ISS-05` (Group 3).
- **Unresolved — Assigned to Group 4:** **`ISS-06` (Phase 5.4 — Reporting Parity: `DashboardViewModel` & `DashboardView.xaml`)** — *Confirmed, local Desktop C#/WPF only, zero Supabase or SQLite schema dependencies.*
- **Unresolved — Deferred to Group 5 (Out of Scope for Group 4):** `ISS-07` through `ISS-13` (Supabase RLS, credential table protection, portal identity migration, `FuelProfitMargins`/`OuterExpenses`/`DsmQrPayments`/tank calibration cloud exposure, `StationSyncTelemetry`, remote Supabase Auth settings, `dsm-auth-admin` unenrolled path).
- **Already Fixed Previously (Retained):** `FIX-06` (`ReportService`, `ReportReconciliationHelper`, `DebtorRepaymentAccountingHelper`, `SettlementWindowResolver`, `DayTotalMdesReportBuilder`, `DayTotalViewModel`, `FinalCalculationViewModel`, `OwnerDashboardViewModel`, `MonthlyPerformanceViewModel`, `DailyPerformanceViewModel`, `ProfitLossViewModel`, `CollectionSummaryViewModel`).

### 2.2 Why Group 4 Findings Belong Together
All Group 4 findings share a single root architectural cause: **legacy ViewModel-local re-implementation of DSM/shift/day financial math outside the canonical `ReportService` + `ReportReconciliationHelper` + `DsmEntryCalculationBuilder` pipeline**. Consolidating `DashboardViewModel` onto canonical reporting services resolves all Shift C, connected-pump, Collection Reduction, Oil/DEF, Unified DSM Mode, and itemized collection parity defects in one isolated local UI/ViewModel workstream.

---

## 3. Evidence, Classification & Exact File References

### 3.1 Primary Target (`ISS-06`): `DashboardViewModel` & `DashboardView.xaml` — **HIGH (VERIFIED)**

| Sub-Issue ID | Severity | Classification | Exact File & Line References | Confirmed Behavior & Divergence vs. Canonical `ReportService` |
|---|---|---|---|---|
| `G4-01` | **HIGH** | `VERIFIED` | `DashboardViewModel.cs:295-301, 333-337, 494`; `DashboardView.xaml:199-250` | **Drops Shift C completely:** `NightShift = null` (`:297`); `TodayTotalLitres` (`:300-301`) sums only `MorningShift + AfternoonShift`; `LoadDataAsync` (`:335-337`) skips any entry where `!isTodayA && !isTodayB` (`continue;`); `AggregateShiftSummary` (`:494`) matches raw `s.ShiftType == shiftType` without `_shiftCycleService.NormalizeShiftType` (misses `"I"`, `"II"`, `"III"`, lowercase `"a"`/`"b"`/`"c"`). `DashboardView.xaml:199-250` renders a 2-column grid for Shift A & Shift B with no Shift C card bound to `NightShift`. |
| `G4-02` | **HIGH** | `VERIFIED` | `DashboardViewModel.cs:277, 329, 498` vs `ReportService.cs:49, 759, 1886-2062` | **Skips `MergeConnectedPumpEntries`:** Iterates raw unmerged `DsmEntry` rows and recalculates each entry individually. Slave entries (`ReconciledToPumpId != null`) with copied/duplicated nozzle readings double-count gross fuel sales and litres, or fail to merge primary/slave collections & testing. |
| `G4-03` | **HIGH** | `VERIFIED` | `DashboardViewModel.cs:373-397, 520-547` vs `DsmCalculationService.cs:13-55` & `DsmEntryCalculationBuilder.cs:71-125` | **Omits `CollectionReduction`, `SettledDebtorRepayments`, Unified `OilSale`/`DefSale`, and `ProductSales`:** Builds incomplete `DsmEntryDto` instances directly without `CollectionReduction`, `CollectionReductionRemark`, `OilSale`, `DefSale`, `SettledDebtorRepayments`, `IncludeSettledDebtorRepaymentsInCollection`, or legacy `OilDefSalesTotal` (`ReportService.cs:1029-1047`), causing divergence in both Legacy and Unified DSM Entry modes. |
| `G4-04` | **HIGH** | `VERIFIED` | `DashboardViewModel.cs:299-316, 402` | **`TotalCreditorsToday` infinite accumulation bug:** Lines `299-316` reset `TodayTotalSale`, `TodayCollection`, `TodayTotalMismatch`, `TodayTotalPhonePe`, etc. to `0`, but **never reset `TotalCreditorsToday = 0`**. Line `402` executes `TotalCreditorsToday += (double)calc.TotalCreditors;`, inflating `TotalCreditorsToday` on every date change or auto-reload (`OnOperationalDataChanged`). |
| `G4-05` | **MEDIUM** | `VERIFIED` | `DashboardViewModel.cs:346-365, 408-412, 525-573` vs `ReportService.cs:250-290, 895-935` | **Incomplete digital, TID/OTP itemized, QR, `Cash3`, `Others`, and `DynamicItems` aggregation:** (a) Reads only scalar `PaymentCollection` columns, ignoring `PaymentCollection.Items` (TID/OTP-itemized PhonePe/CreditCard/PetroCard entries when scalars are 0) and `DsmQrPayments` (`QrPayments`); (b) Shift A reads `PhonePeMorning + PhonePeNight` while ignoring `PhonePeDay`, and Shift C (`PhonePeNight`/`CreditCardNight`/`PetroCardNight`) is dropped; (c) `DynamicItemsTotal` is passed into `calc` (`:387`) but omitted from `TodayTotalPhonePe`/`TodayTotalCreditCard`/`TodayTotalPetroCard` and `AggregateShiftSummary.TotalDigitalPayments` (`:567-573`); (d) `TodayTotalCash` (`:302`) and `TodayTotalDigital` (`:303`) are set to `0` and never computed; (e) `Cash3` denominations are ignored in `TodayTotalCashInHand` and `TotalCash`; (f) `AggregateShiftSummary` omits `PaymentCollection.Others`. |
| `G4-06` | **MEDIUM** | `VERIFIED` | `DashboardViewModel.cs:399, 426-431, 455` vs `ReportService.cs:90, 807, 1796` & `ReportReconciliationHelper.cs:169-247` | **Testing, shift-level expenses, Personal Ledger, and `TodayTotalMismatch` formula divergence:** (a) `TodayTotalSale` sums `calc.GrossSales` (includes testing), whereas `DayTotalViewModel` uses net customer fuel sales (`DsrTotalFuelAmount`) and `OwnerDashboardViewModel` uses `TotalFuelAmount + OtherCashTotal + OilDefSalesTotal`; (b) Shift-level expenses are added to `TodayCollection` (`:429`), whereas `ReportService` (`:807`) marks `IsShiftLevel` expenses separately and excludes them from operational DSM `ExpensesTotal`; (c) `KhandharePetroleumEntries` are included in `calc.Expenses` (`:370`) but omitted from `TodayTotalExpenses` (`:405`); (d) `TodayTotalMismatch` (`:455`) adds `totalDsmShort` back into `TodayCollection` rather than reporting canonical `dayReport.Difference` / `OwnerDashboardViewModel.TodayTotalMismatch`. |
| `G4-07` | **MEDIUM** | `VERIFIED` | `DashboardViewModel.cs:788-854`; `DashboardView.xaml:360-395` | **AGS dashboard section drops Shift C & assumes 2 shifts/day:** `LoadAgsDataAsync` initializes `AgsShiftCHsd/MsI/MsII/Total` (`:790`) but its `foreach` loop (`:803-815`) only checks `ShiftType == "A"` and `"B"`; `NozzleDaySummaries` (`:836`) hardcodes `ShiftCLitres = 0`; `AgsStatusLabel` (`:843-853`) divides against 2 shifts/day (`totalDays * 2`) even though `AgsAllShiftsImported` (`:731`) checks `totalDays * 3`. |
| `G4-08` | **LOW** | `VERIFIED` | `DashboardViewModel.cs:277` vs `RepositoryImplementations.cs:587-600` | **Extra day fetched on repository queries:** Calls `GetEntriesForDateRangeAsync(StartDate, EndDate.AddDays(1))` and `GetShiftsByDateRangeAsync(StartDate, EndDate.AddDays(1))` even though `GetEntriesForDateRangeAsync` already uses `< end.AddDays(1)`, unnecessarily loading `D+1` shifts/entries into `shiftExpenses` (`todayShiftIds` includes `EndDate+1` shifts if not filtered — wait: `todayShifts` filters `ShiftDate.Date <= EndDate.Date`, so `todayShiftIds` is safe, while `entries` fetches an unused day's graph). |

### 3.2 Sibling Finding Inspected During Phase 5 Audit (Separate Scope Question)

| Area | Severity | Classification | Exact File & Line References | Current Behavior vs. Canonical `ReportService` |
|---|---|---|---|---|
| **Sibling: `DsmPerformanceViewModel` + `OwnerCalculationService`** | **MEDIUM–HIGH** | `VERIFIED` | `DsmPerformanceViewModel.cs:115-178`; `OwnerCalculationService.cs:11-75`; `IOwnerCalculationService.cs:25-52` | `DsmPerformanceViewModel` delegates to `OwnerCalculationService.Calculate(entries, ...)`: (1) does **not** run `ReportService.MergeConnectedPumpEntries` across entries; (2) omits `PaymentCollection.CollectionReduction`; (3) ignores `DsmQrPayments` inside `PhonePeDirect`; (4) does **not** handle Unified DSM `OilSale`/`DefSale` or `SettledDebtorRepayments`. *(Note: `DsmPersonalLedgerRegressionTests.Scenario20_OwnerCalculationService_IncludesCash3AndItemizedPaymentFallback` explicitly tests `OwnerCalculationService`'s current `AdjustedCollection`/`Mismatch` contract, so modifying `OwnerCalculationService` requires care.)* |
| **`CollectionSummaryViewModel` vs `OwnerDashboardViewModel` (`dashboard_validation_report.md`)** | **LOW** (Intentional Display Difference — Documented) | `VERIFIED` | `CollectionSummaryViewModel.cs:170, 227, 307`; `DashboardValidationTest.cs:210-255` | Confirmed **not a calculation bug** in `CollectionSummaryViewModel`: it delegates each day to `_reportService.CalculateDayReport(...)` (`:170`) and sets `DayTotal = dayReport.ActualCollection` (`:227`). In `dashboard_validation_report.md` (`2040-10-22`), `CollectionSummaryViewModel.GrandTotal` showed `900.00` only because that test fixture had `Cash1=300, Cash2=200, PhonePe=200, PhonePeCard=100, CreditCard=100` (`ActualCollection = 900.00`) while `OwnerDashboardViewModel.TodayTotalCollection` showed `1451.75` (`900 + Testing/Expenses/OilDef` or separate fixture rule on `2040-10-22`). |
| **`OwnerDashboardViewModel`, `DayTotalViewModel`, `FinalCalculationViewModel`, `DailyPerformanceViewModel`, `MonthlyPerformanceViewModel`, `ProfitLossViewModel`, `ReportsViewModel`** | N/A | `ALREADY ALIGNED` | `OwnerDashboardViewModel.cs:295`, `DayTotalViewModel.cs:488`, `FinalCalculationViewModel.cs:472`, `DailyPerformanceViewModel.cs:174`, `MonthlyPerformanceViewModel.cs:135`, `ProfitLossViewModel.cs:414`, `ReportsViewModel.cs:119` | All already delegate to `ReportService.CalculateDayReport` / `CalculateShiftReport` + `ReportReconciliationHelper` (covered by `FIX-06`). |

---

## 4. Root Cause Analysis

1. **Historical Pre-`ReportService` Logic Retained in `DashboardViewModel`:** When canonical reporting (`ReportService`, `ReportReconciliationHelper`, `DebtorRepaymentAccountingHelper`, `ShiftCycleService`) was introduced and adopted across `OwnerDashboardViewModel`, `DayTotalViewModel`, `FinalCalculationViewModel`, `DailyPerformanceViewModel`, `MonthlyPerformanceViewModel`, and `ProfitLossViewModel`, `DashboardViewModel` continued computing KPIs manually using direct loops over raw `DsmEntry` rows and `DsmCalculationService.Calculate(new DsmEntryDto { ... })`.
2. **UI Screen Deprecation / Unwired State:** Because `MainWindow.xaml` navigates Managers to `DsmEntry`, `FinalCalculation`, `DayTotal`, etc., and Owners to `OwnerDashboardViewModel`, `DashboardViewModel` was not updated during later features (3-shift `C`, `CollectionReduction`, `PaymentCollection.Items`, `QrPayments`, `OilSale`/`DefSale`, `UnifiedDsmEntryEnabled`, `Reconciliation_IncludeDebtorRepayment`, connected-pump merging), leaving stale logic and state-reset omissions (`TotalCreditorsToday`).

---

## 5. Affected Components, Callers & Dependencies

- **Primary Files:**
  - `src/FuelPro.UI/ViewModels/DashboardViewModel.cs`
  - `src/FuelPro.UI/Views/DashboardView.xaml` (only if Shift C card / NightShift binding is approved)
  - `tests/FuelPro.Tests/FinancialPipelineIntegrationTests.cs` (`lines 243-306` — asserts `dashboardVm.TodayTotalSale == 3000` and `dashboardVm.TodayTotalMismatch == 50`)
  - `tests/FuelPro.Tests/Phase217UiConsistencyAndShiftCTests.cs` (`lines 319-325` — tests `RepaymentShiftOptions`)
  - `tests/FuelPro.Tests/DsmEntryPipelineTests.cs`, `tests/FuelPro.Tests/UnifiedDsmEntryModeTests.cs` (register `DashboardViewModel` in test DI containers)
- **Consumed Canonical Core Services (No Breaking Changes Needed):**
  - `IReportService` / `ReportService` (`CalculateDayReport`, `CalculateShiftReport`, `MergeConnectedPumpEntries`)
  - `ReportReconciliationHelper`
  - `IShiftCycleService` / `ShiftCycleService` (`NormalizeShiftType`)
  - `ISettingsRepository`, `IExpenseRepository`, `IShiftOtherCashRepository`, `ICreditorRepaymentRepository`, `IDsmEntryRepository`, `IShiftRepository`
- **Untouched Boundaries:**
  - Zero changes to `FuelProDbContext`, SQLite schemas, EF migrations, `SyncEngine`, `SyncConfigService`, Supabase SQL/RLS, Edge Functions, or `src/dsm-pwa`.

---

## 6. Client Compatibility Risks

1. **Breaking `DashboardViewModel` Public Property Contracts Bound to `DashboardView.xaml` or Tests (`MEDIUM`):**
   - `DashboardView.xaml` binds `TodayTotalSale` under card label `"Today's Gross Sales"`, `TodayCollection`, `TodayTotalMismatch`, `PendingMismatchCount`, `TotalCreditorsToday`, `TodayTotalPhonePe`, `TodayTotalPhonePeCardMorning`, `TodayTotalPhonePeCardNight`, `TodayTotalCreditCard`, `TodayTotalPetroCard`, `TodayTotalBankCash`, `TodayTotalCashInHand`, `TodayTotalExpenses`, `MorningShift`, `AfternoonShift`, `TodayDebtorsList`, `OutstandingCreditors`, `Repayments`, and AGS properties. All existing property names and types must be preserved.
   - `FinancialPipelineIntegrationTests.cs:258` explicitly asserts `dashboardVm.TodayTotalSale == 3000` (matching `ownerVm.TodayTotalSale == 3000`, i.e., `dayReport.TotalFuelAmount + dayReport.OtherCashTotal + dayReport.OilDefSalesTotal`) and line `301` asserts `dashboardVm.TodayTotalMismatch == 50`. Changing either metric's definition will break that existing test unless explicitly approved and updated.
2. **Thread/DI Headless Safety in `DashboardViewModel` (`LOW`):**
   - `DashboardViewModel()` currently uses `App.Services.GetRequiredService<...>()` inside its constructor and fires `_ = LoadDataAsync(); _ = LoadAgsDataAsync();` without waiting. Note that `ReportService.CalculateDayReport` synchronously reads `ICollectionTypeService` / `IFeatureToggleService` via `_serviceProvider`; keeping DI resolution compatible with test hosts (`App.Services`) is essential.
3. **Zero Impact on Deployed Sync / DSM PWA / Financial Database Records (`NONE`):**
   - Read-only UI aggregation fix; no database writes or sync payload schema changes.

---

## 7. Proposed Targeted Remediation (Do Not Implement Until Approved)

1. **Align `DashboardViewModel.LoadDataAsync()` with `ReportService.CalculateDayReport` & `CalculateShiftReport`:**
   - Reset **all** KPI properties at the start of `LoadDataAsync()`, including `TotalCreditorsToday = 0`, `TodayTotalCash = 0`, `TodayTotalDigital = 0`.
   - Pass exact `[StartDate.Date, EndDate.Date]` (removing unnecessary `.AddDays(1)` double-shift fetch where repository already treats end date inclusively, while fetching repayments across `[StartDate.Date, EndDate.Date.AddDays(1)]` per `SettlementWindowResolver` D/D+1 compatibility just as `OwnerDashboardViewModel` / `DayTotalViewModel` do — note `OwnerDashboardViewModel.cs:276` queries `RepaymentDate < endExclusive`! Check `SettlementWindowResolver`: D+1 Shift A repayments settle onto Date D! Let's ensure Group 4 loads `StartDate`..`EndDate.AddDays(1)` for `repayments` when passing to `ReportService.CalculateDayReport`!).
   - Call `_reportService.CalculateDayReport(...)` (matching `OwnerDashboardViewModel.cs:280-303`) using configured `Settings` rates and station name so connected-pump merging (`MergeConnectedPumpEntries`), `CollectionReduction`, `DynamicItemsTotal`, PineLabs deduplication, `DsmQrPayments`, itemized `PaymentCollection.Items`, `OilSale`/`DefSale`, `OilDefSalesTotal`, `SettledDebtorRepayments`, and `UnifiedDsmEntryEnabled` / `Reconciliation_IncludeDebtorRepayment` feature flags work identically to canonical reports.
   - Populate `MorningShift` (`"A"`), `AfternoonShift` (`"B"`), and `NightShift` (`"C"`) using `_shiftCycleService.NormalizeShiftType` + `MergeConnectedPumpEntries` + `_reportService.CalculateShiftReport` (or normalized merged shift summaries), and sum `TodayTotalLitres` across all 3 shifts (`dayReport.TotalFuelLitres` / `DsrTotalFuelLitres` per decision).
   - Map canonical `dayReport` totals cleanly to `TodayTotalBankCash`, `TodayTotalCashInHand` (including `Cash3`), `TodayTotalCash`, `TodayTotalPhonePe` (Direct + QR + Card or itemized consistently), `TodayTotalPhonePeCardMorning`, `TodayTotalPhonePeCardNight`, `TodayTotalCreditCard`, `TodayTotalPetroCard`, `TodayTotalDigital`, `TodayTotalExpenses`, `TotalCreditorsToday`, `TodayCollection` (`dayReport.ActualCollection`), `TodayTotalSale`, and `TodayTotalMismatch`.
   - Compute `PendingMismatchCount` and `entryCalculations` from merged entries via `ReportService.MergeConnectedPumpEntries(entries)` so connected master/slave pairs do not generate false pending-mismatch alerts.
2. **Fix AGS Shift C Handling in `DashboardViewModel.LoadAgsDataAsync()`:**
   - Add `else if (normalizedShift == "C")` handling (`AgsShiftCHsd`, `AgsShiftCMsI`, `AgsShiftCMsII`, `AgsShiftCTotal`), populate `ShiftCLitres` in `NozzleDaySummaries` (`DayTotal = shiftA + shiftB + shiftC`), and align `AgsStatusLabel` with 3-shift operational days (`totalDays * 3` / matching `AgsAllShiftsImported`).
3. **Update `DashboardView.xaml` (Subject to Approval):**
   - Expand Shift Breakdown `UniformGrid` from `Columns="2"` to `Columns="3"` (adding `Shift C — Night` bound to `NightShift`, renaming `Shift B — Day` consistently) and add `Shift C (L)` column in the AGS Nozzle table if Shift C UI display is approved.

---

## 8. Required Regression Tests (`tests/FuelPro.Tests/Group4ReportingParityTests.cs`)

1. **Shift A + B + C Inclusion Parity:** 3-shift operational day (`A`, `B`, `C` plus aliases `"I"`, `"II"`, `"III"`) matches `ReportService.CalculateDayReport` totals and populates `MorningShift`, `AfternoonShift`, and `NightShift` (plus AGS Shift C totals).
2. **Connected Pump Master/Slave Merging:** Master + Slave connected pump entries with overlapping nozzle readings do not double-count `TodayTotalSale`, `TodayTotalLitres`, or `PendingMismatchCount`.
3. **Collection Reduction & Dynamic Collections / Itemized TID Parity:** `CollectionReduction`, `DynamicPayments` (`SBI_REDEEM`/`PAYTM`), and itemized `PaymentCollection.Items` + `DsmQrPayments` reflect identically between `DashboardViewModel` and `ReportService.CalculateDayReport`.
4. **Testing Exclusion / Parity:** Shift entries containing fuel testing (`TestingEntries`) match the approved `TodayTotalSale` and `TodayTotalMismatch` rule across `DashboardViewModel` and `OwnerDashboardViewModel`.
5. **Settled Debtor Repayments & Unified DSM Mode Parity (`OilSale`, `DefSale`, `Reconciliation_IncludeDebtorRepayment`):** Unified DSM Entry mode with `OilSale`, `DefSale`, and D/D+1 settled repayments matches `ReportService.CalculateDayReport` / `OwnerDashboardViewModel`.
6. **Reload Idempotency (`TotalCreditorsToday`):** Calling `LoadDataAsync()` multiple times resets `TotalCreditorsToday` and all KPI properties cleanly without accumulating prior values.
7. **Shift-Level Expenses & `Cash3` Parity:** Shift-level `Expense` rows (`ShiftId != null`, `DsmEntryId == null`) and `Cash3` denominations follow canonical `ReportService` behavior.

---

## 9. Dependencies, Prerequisites & Out-of-Scope Items

- **Prerequisites:** Only Founder decisions in Section 12 below. No Group 5 cloud work, no database migrations, and no unfinished automated blockers exist from Groups 2–3. *(Manual WPF interactive smoke testing from Groups 2–3 remains a user release checklist item.)*
- **Explicitly Out of Scope for Group 4:**
  - `ISS-07`..`ISS-13` (Supabase RLS, Portal tables/identity, `FuelProfitMargins`/`OuterExpenses`/`DsmQrPayments` sync, `StationSyncTelemetry`, Supabase Auth config, `dsm-auth-admin` unenrolled fallback).
  - Rewriting `ReportService`, `DsmCalculationService`, `ReportReconciliationHelper`, `SettlementWindowResolver`, or Mitali 3-shift nozzle continuity logic.
  - Modifying Supabase SQL, Edge Functions, DSM PWA, SQLite schemas, or installers.

---

## 10. Recommended Implementation Sequence (Upon Approval)

1. Confirm Founder Decisions (`Q1`–`Q4` in Section 12).
2. Update `DashboardViewModel.cs` to delegate day/shift computations to `IReportService` (`CalculateDayReport` / `MergeConnectedPumpEntries`) and fix `LoadAgsDataAsync()` Shift C aggregation + `TotalCreditorsToday` reset.
3. Update `DashboardView.xaml` (3-shift card + AGS Shift C column, if approved) and update any affected assertions in `FinancialPipelineIntegrationTests.cs` only per Founder decision on `Q1`/`Q2`.
4. Create `tests/FuelPro.Tests/Group4ReportingParityTests.cs` covering all 7 parity scenarios.
5. Build `FuelPro.sln --no-restore` and run targeted reporting & pipeline test suites (`Group4ReportingParityTests`, `FinancialPipelineIntegrationTests`, `DashboardValidationTest`, `DsmEntryPipelineTests`, `UnifiedDsmEntryModeTests`, `UnifiedDsmReconciliationAndRepaymentTests`, `ReportServiceTests`, `Phase217UiConsistencyAndShiftCTests`, `ConnectedPumpsReconciliationTests`).

---

## 11. Estimated Complexity

- **Estimated Complexity:** **Medium**
  - Canonical `ReportService` infrastructure already exists and is battle-tested; replacing `DashboardViewModel`'s manual loops is localized, but careful reconciliation of existing KPI semantics (`TodayTotalSale`, `TodayTotalMismatch`, `TodayTotalPhonePeCardMorning`/`Night`, `TodayTotalBankCash`/`CashInHand`, `MorningShift`/`AfternoonShift`/`NightShift`) and AGS UI bindings is required so no existing bindings or approved business contracts break.

---

## 12. Questions Requiring Founder Approval

1. **`Q1 — TodayTotalSale` (Gross vs Net DSR Fuel Sales):**  
   `OwnerDashboardViewModel.TodayTotalSale` (`OwnerDashboardViewModel.cs:312`) reports `dayReport.TotalFuelAmount + dayReport.OtherCashTotal + dayReport.OilDefSalesTotal` (**gross fuel before testing subtraction**), and `FinancialPipelineIntegrationTests.cs:258-259` explicitly asserts `dashboardVm.TodayTotalSale == 3000` and `ownerVm.TodayTotalSale == 3000` (while `dayTotalVm.TotalDayFuelSaleAmount == 2950` net DSR). Furthermore, `DashboardView.xaml:68` labels the card `"Today's Gross Sales"`.  
   Should `DashboardViewModel.TodayTotalSale` **match `OwnerDashboardViewModel`** (`dayReport.TotalFuelAmount + dayReport.OtherCashTotal + dayReport.OilDefSalesTotal`), **or** change to **net DSR sales** (`dayReport.DsrTotalFuelAmount + dayReport.OtherCashTotal + dayReport.OilDefSalesTotal`, updating the card label and `FinancialPipelineIntegrationTests`)?
2. **`Q2 — TodayTotalMismatch` Semantics:**  
   `FinancialPipelineIntegrationTests.cs:301` currently expects `dashboardVm.TodayTotalMismatch == 50` (unexplained excess after adding `totalDsmShort` back), whereas `OwnerDashboardViewModel.TodayTotalMismatch` (`OwnerDashboardViewModel.cs:541`) equals `-1050` (`dayReport.Difference < -0.01 ? -dayReport.TotalDsmShort : (dayReport.Difference > 0.01 ? dayReport.Difference : 0)`) and `DayTotalViewModel.Difference` equals `dayReport.Difference`.  
   Should `DashboardViewModel.TodayTotalMismatch` align strictly with `OwnerDashboardViewModel.TodayTotalMismatch` (canonical `dayReport.Difference` / `-dayReport.TotalDsmShort`, updating `FinancialPipelineIntegrationTests.cs:301`), or keep `DashboardViewModel`'s separate formula?
3. **`Q3 — `DashboardView.xaml` Shift C UI Changes:**  
   Since `DashboardView` is currently unwired from `MainWindow.xaml` (only instantiated via DI/`DashboardView.xaml` if opened), should Group 4 also update `DashboardView.xaml` (`UniformGrid Columns="3"` adding the Shift C card bound to `NightShift`, plus Shift C column in `NozzleDaySummaries`), or leave XAML untouched and update only `DashboardViewModel`?
4. **`Q4 — Sibling Scope (`DsmPerformanceViewModel` / `OwnerCalculationService`):**  
   Should Group 4 remain **strictly scoped to `ISS-06` (`DashboardViewModel` / `DashboardView.xaml`)**, or should we also remediate `DsmPerformanceViewModel` / `OwnerCalculationService` (adding `MergeConnectedPumpEntries`, `CollectionReduction`, `QrPayments`, and Unified `OilSale`/`DefSale` support) within Group 4?

---

## 13. Final Recommendation

**Recommendation: B. READY WITH CONDITIONS**

Group 4 (`ISS-06` — `DashboardViewModel` reporting parity) has a clear, verified scope, exact root causes, and zero Supabase, schema, or cross-component sync blockers. Implementation can begin cleanly as soon as you confirm the four contract/scope decisions (`Q1`–`Q4` above), particularly `TodayTotalSale` and `TodayTotalMismatch` semantics relative to `OwnerDashboardViewModel` and `FinancialPipelineIntegrationTests.cs`.

### Exact Proposed Implementation Boundaries (Once Approved)
- **Allowed:** `src/FuelPro.UI/ViewModels/DashboardViewModel.cs`, `src/FuelPro.UI/Views/DashboardView.xaml` (if `Q3` approved), `src/FuelPro.UI/ViewModels/DsmPerformanceViewModel.cs` / `src/FuelPro.Core/Services/OwnerCalculationService.cs` (only if `Q4` approved), targeted updates to `tests/FuelPro.Tests/FinancialPipelineIntegrationTests.cs` (only if `Q1`/`Q2` changes assertions), and new `tests/FuelPro.Tests/Group4ReportingParityTests.cs` + `docs/remediation/REPORTING_PARITY.md`.
- **Prohibited:** Modifying `ReportService` formulas, `DsmCalculationService` formulas, `SettlementWindowResolver`, database schemas/migrations, `SyncConfigService`/`SyncEngine`, Supabase RLS/Edge Functions, DSM PWA, installer, or any pre-existing uncommitted work.
