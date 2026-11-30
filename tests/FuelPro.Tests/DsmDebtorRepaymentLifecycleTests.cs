using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.Sync;
using FuelPro.UI;
using FuelPro.UI.Printing;
using FuelPro.UI.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Xunit;

namespace FuelPro.Tests;

[Collection("PumpConfiguration")]
public class DsmDebtorRepaymentLifecycleTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly ServiceProvider _serviceProvider;
    private readonly IServiceProvider? _prevServices;
    private readonly string? _prevDbPath;

    public DsmDebtorRepaymentLifecycleTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _prevServices = App.Services;
        _prevDbPath = App.DbPath;

        _tempDir = Path.Combine(Path.GetTempPath(), "FuelPro_RepaymentLifecycle_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "fuelPro.db");

        if (System.Windows.Application.Current == null)
        {
            new System.Windows.Application();
        }

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(options =>
            options.UseSqlite($"Data Source={_dbPath}"),
            ServiceLifetime.Transient);

        services.AddSingleton<ICredentialFileService>(
            new LocalCredentialFileService(Path.Combine(_tempDir, "credentials")));

        services.AddTransient<ISettingsRepository, SettingsRepository>();
        services.AddTransient<IUserRepository, UserRepository>();
        services.AddTransient<IShiftRepository, ShiftRepository>();
        services.AddTransient<IDsmEntryRepository, DsmEntryRepository>();
        services.AddTransient<INozzleReadingRepository, NozzleReadingRepository>();
        services.AddTransient<IPaymentRepository, PaymentRepository>();
        services.AddTransient<IDebitEntryRepository, DebitEntryRepository>();
        services.AddTransient<ITestingEntryRepository, TestingEntryRepository>();
        services.AddTransient<IExpenseRepository, ExpenseRepository>();
        services.AddTransient<ICashDenominationRepository, CashDenominationRepository>();
        services.AddTransient<IDsmProfileRepository, DsmProfileRepository>();
        services.AddTransient<ICreditorRepaymentRepository, CreditorRepaymentRepository>();
        services.AddTransient<IAgsImportRepository, AgsImportRepository>();
        services.AddTransient<ICreditorRepository, CreditorRepository>();
        services.AddTransient<IPumpExpenseRepository, PumpExpenseRepository>();
        services.AddTransient<IDebtorVehicleRepository, DebtorVehicleRepository>();
        services.AddTransient<IDsmPersonalDebtorRepository, DsmPersonalDebtorRepository>();
        services.AddScoped<IShiftOtherCashRepository, ShiftOtherCashRepository>();
        services.AddScoped<IShiftFuelRateRepository, ShiftFuelRateRepository>();

        services.AddSingleton<AuthService>();
        services.AddTransient<DsmEntryService>();
        services.AddTransient<ShiftCalculationService>();
        services.AddSingleton<IDsmCalculationService, DsmCalculationService>();
        services.AddSingleton<IOwnerCalculationService, OwnerCalculationService>();
        services.AddSingleton<ITidCalculationService, TidCalculationService>();
        services.AddScoped<IShiftAggregationService, ShiftAggregationService>();
        services.AddScoped<IReportService, ReportService>();
        services.AddTransient<IAgsInventoryService, MockAgsInventoryService>();
        services.AddTransient<IFinancialCalculationService, MockFinancialCalculationService>();

        services.AddTransient<PrintService>();
        services.AddTransient<ExcelExportService>();
        services.AddTransient<IAuditLogService, AuditLogService>();
        services.AddTransient<IDayLockService, DayLockService>();
        services.AddTransient<IFeatureToggleService, FeatureToggleService>();
        services.AddTransient<ICollectionTypeService, CollectionTypeService>();
        services.AddTransient<IStationConfigurationService, StationConfigurationService>();
        services.AddTransient<IShiftCycleService, ShiftCycleService>();

        services.AddSingleton<SyncConfigService>();
        services.AddSingleton<SyncEngine>();
        services.AddSingleton<DsmSubmissionPollingService>();
        services.AddTransient<DsmAuthAdminService>();
        services.AddTransient<SupabaseDsmService, FakeSupabaseDsmService>();
        services.AddSingleton<DraftService>();

        services.AddTransient<FinalCalculationViewModel>();
        services.AddTransient<DayTotalViewModel>();
        services.AddTransient<DsmEntryViewModel>();

        _serviceProvider = services.BuildServiceProvider();

        typeof(App).GetProperty("Services")?.SetValue(null, _serviceProvider);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _dbPath);

        var now = DateTime.Now;
        PumpConfiguration.InitializeFromDb(new List<PumpMapping>
        {
            new PumpMapping { PumpId = 1, NozzleNumber = 1, FuelType = "MS-I", TankName = "MS - 20KL", IsActive = true, CreatedAt = now },
            new PumpMapping { PumpId = 1, NozzleNumber = 3, FuelType = "HSD", TankName = "HSD - 20KL", IsActive = true, CreatedAt = now },
        });

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        PumpConfiguration.ResetToDefaults();
        typeof(App).GetProperty("Services")?.SetValue(null, _prevServices);
        typeof(App).GetProperty("DbPath")?.SetValue(null, _prevDbPath);
        _serviceProvider.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    private async Task SeedCreditorsAsync(params string[] names)
    {
        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        foreach (var name in names)
        {
            if (!await db.Creditors.AnyAsync(c => c.Name == name))
            {
                db.Creditors.Add(new Creditor { Name = name, IsActive = true });
            }
        }
        await db.SaveChangesAsync();
    }

    private DsmEntryViewModel CreateConfiguredVm(DateTime date, string shift, string dsmName)
    {
        var vm = new DsmEntryViewModel(_serviceProvider);
        vm.SelectedDate = date;
        vm.SelectedShift = shift;
        vm.DsmName = dsmName;
        vm.SelectedPump = vm.PumpOptions.First(p => p.PumpId == 1);

        vm.NozzleReadings.Clear();
        vm.NozzleReadings.Add(new NozzleReadingRow
        {
            PumpId = 1,
            NozzleNumber = 1,
            FuelType = "MS-I",
            OpeningReading = 1000,
            ClosingReading = 1100,
            Rate = 100
        }); // 10,000 gross
        vm.NozzleReadings.Add(new NozzleReadingRow
        {
            PumpId = 1,
            NozzleNumber = 3,
            FuelType = "HSD",
            OpeningReading = 500,
            ClosingReading = 500,
            Rate = 90
        }); // 0 gross

        vm.Cash2.Denom500 = 12; // 6,000 cash
        vm.PhonePeMorning = 4000.0;
        vm.RecalculateAll();
        return vm;
    }

    [Fact]
    public async Task TestA_ManualEntry_DebtorChange_PreservesUiName_UpdatesInPlace_AndUpdatesShiftAndDayReports()
    {
        var testDate = DateTime.Today;
        await SeedCreditorsAsync("RAJLAXMI TRANSPORT", "SAIRAJ TRANSPORT");

        using var vm = CreateConfiguredVm(testDate, "A", "DSM Alpha");
        vm.AddDebtorRepaymentCommand.Execute(null);
        Assert.Single(vm.DebtorRepayments);

        vm.DebtorRepayments[0].DebtorName = "RAJLAXMI TRANSPORT";
        vm.DebtorRepayments[0].PaymentMode = "Cash";
        vm.DebtorRepayments[0].Amount = 895.0;
        vm.DebtorRepayments[0].Notes = "Settlement slip";

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);
        Assert.False(vm.IsDirty);
        Assert.Single(vm.DebtorRepayments);
        Assert.Equal("RAJLAXMI TRANSPORT", vm.DebtorRepayments[0].DebtorName);
        int initialRepId = vm.DebtorRepayments[0].CreditorRepaymentId;
        Assert.True(initialRepId > 0);
        int entryId = vm.EditingEntryId ?? 0;
        Assert.True(entryId > 0);

        // Even when Creditors list actually changes (forcing Clear + rebuild), DebtorName & IsDirty must stay intact.
        await SeedCreditorsAsync("NEW FLEET LOGISTICS");
        await vm.LoadSuggestionsAsync();
        Assert.Single(vm.DebtorRepayments);
        Assert.Equal("RAJLAXMI TRANSPORT", vm.DebtorRepayments[0].DebtorName);
        Assert.False(vm.IsDirty);

        // Change debtor to SAIRAJ TRANSPORT and save again
        vm.DebtorRepayments[0].DebtorName = "SAIRAJ TRANSPORT";
        Assert.True(vm.IsDirty);
        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);
        Assert.False(vm.IsDirty);
        Assert.Equal("SAIRAJ TRANSPORT", vm.DebtorRepayments[0].DebtorName);
        Assert.Equal(initialRepId, vm.DebtorRepayments[0].CreditorRepaymentId);

        // Explicit suggestion refresh after save must keep SAIRAJ TRANSPORT and clean state
        await vm.LoadSuggestionsAsync();
        Assert.Equal("SAIRAJ TRANSPORT", vm.DebtorRepayments[0].DebtorName);
        Assert.False(vm.IsDirty);

        // Database verification: 1 record updated in place, zero RAJLAXMI records
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var allReps = await db.CreditorRepayments.ToListAsync();
            Assert.Single(allReps);
            Assert.Equal(initialRepId, allReps[0].CreditorRepaymentId);
            Assert.Equal("SAIRAJ TRANSPORT", allReps[0].CreditorName);
            Assert.Equal(895.0, allReps[0].Amount, 2);
            Assert.Contains($"[Entry:{entryId}:0]", allReps[0].ChequeNo ?? "");
            Assert.DoesNotContain(allReps, r => r.CreditorName.Contains("RAJLAXMI", StringComparison.OrdinalIgnoreCase));
        }

        // Shift Total & Day Total ViewModels + Reports must reflect SAIRAJ TRANSPORT
        using var finalVm = new FinalCalculationViewModel();
        finalVm.SelectedDate = testDate;
        finalVm.SelectedShift = "A";
        await finalVm.RefreshCommand.ExecuteAsync(null);

        Assert.Single(finalVm.DebtorRepayments);
        Assert.Equal("SAIRAJ TRANSPORT", finalVm.DebtorRepayments[0].CreditorName);
        Assert.Equal(895.0, finalVm.DebtorRepayments[0].Amount, 2);
        Assert.NotNull(finalVm.CurrentReport);
        Assert.Single(finalVm.CurrentReport!.DebtorRepayments);
        Assert.Equal("SAIRAJ TRANSPORT", finalVm.CurrentReport.DebtorRepayments[0].CreditorName);
        Assert.Equal(895m, finalVm.CurrentReport.DebtorRepayments[0].Amount);

        using var dayVm = new DayTotalViewModel();
        dayVm.SelectedPreset = "Custom";
        dayVm.StartDate = testDate;
        dayVm.EndDate = testDate;
        await dayVm.RefreshCommand.ExecuteAsync(null);

        Assert.Single(dayVm.DebtorRepayments);
        Assert.Equal("SAIRAJ TRANSPORT", dayVm.DebtorRepayments[0].CreditorName);
        Assert.NotNull(dayVm.CurrentReport);
        Assert.Single(dayVm.CurrentReport!.DebtorRepayments);
        Assert.Equal("SAIRAJ TRANSPORT", dayVm.CurrentReport.DebtorRepayments[0].CreditorName);
        Assert.Equal(895m, dayVm.CurrentReport.DebtorRepayments[0].Amount);
    }

    [Fact]
    public async Task TestB_PwaApprovedSubTaggedEntry_HydratesAuthoritativeDb_UpdatesInPlace_AndReopensCleanly()
    {
        var testDate = DateTime.Today;
        await SeedCreditorsAsync("RAJLAXMI TRANSPORT", "SAIRAJ TRANSPORT");
        var submissionId = Guid.NewGuid();
        int entryId;
        int subRepId;

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shift = new Shift { ShiftDate = testDate, ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var entry = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                DsmName = "PWA DSM",
                PumpId = 1,
                GrossSales = 10000m,
                TotalCollection = 10000m
            };
            db.DsmEntries.Add(entry);
            await db.SaveChangesAsync();
            entryId = entry.DsmEntryId;

            db.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = entryId, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 1000, ClosingReading = 1100, Rate = 100, SaleLitres = 100, Amount = 10000 },
                new NozzleReading { DsmEntryId = entryId, NozzleNumber = 3, FuelType = "HSD", OpeningReading = 500, ClosingReading = 500, Rate = 90, SaleLitres = 0, Amount = 0 });

            db.PaymentCollections.Add(new PaymentCollection
            {
                DsmEntryId = entryId,
                PhonePeMorning = 4000,
                CashDeposit = 0
            });
            db.CashDenominations.Add(new CashDenomination
            {
                DsmEntryId = entryId,
                CashType = "Cash2",
                Denom500 = 12,
                TotalAmount = 6000
            });

            var rep = new CreditorRepayment
            {
                RepaymentDate = testDate,
                CreditorName = "RAJLAXMI TRANSPORT",
                PaymentMode = "PhonePe",
                Amount = 895.0,
                ShiftNumber = "A",
                ChequeNo = $"[Sub:{submissionId:N}:0] (PWA Receipt 1)"
            };
            db.CreditorRepayments.Add(rep);
            await db.SaveChangesAsync();
            subRepId = rep.CreditorRepaymentId;

            var originalData = new
            {
                debtorRepayments = new[]
                {
                    new { DebtorName = "RAJLAXMI TRANSPORT", Amount = 895.0, PaymentMode = "PhonePe", Notes = "PWA Receipt 1" }
                }
            };
            var approvedData = new
            {
                DsmEntryId = entryId,
                ShiftId = shift.ShiftId
            };
            db.DsmApprovalAudits.Add(new DsmApprovalAudit
            {
                SubmissionId = submissionId,
                ApprovedBy = "Admin",
                ApprovedAt = DateTime.Now,
                OriginalDataJson = JsonConvert.SerializeObject(originalData),
                ApprovedDataJson = JsonConvert.SerializeObject(approvedData),
                Remarks = "Approved as-is."
            });
            await db.SaveChangesAsync();
        }

        // Load into DsmEntryViewModel
        var dsmRepo = _serviceProvider.GetRequiredService<IDsmEntryRepository>();
        var loadedRes = await dsmRepo.GetFullEntryAsync(entryId);
        Assert.True(loadedRes.Success);

        using (var vm = new DsmEntryViewModel(_serviceProvider))
        {
            await vm.HydrateFromEntryAsync(loadedRes.Data!);

            Assert.Single(vm.DebtorRepayments);
            Assert.Equal(subRepId, vm.DebtorRepayments[0].CreditorRepaymentId);
            Assert.Equal("RAJLAXMI TRANSPORT", vm.DebtorRepayments[0].DebtorName);
            Assert.Equal("PhonePe", vm.DebtorRepayments[0].PaymentMode);
            Assert.Equal(895.0, vm.DebtorRepayments[0].Amount);

            // Change debtor to SAIRAJ TRANSPORT and save
            vm.DebtorRepayments[0].DebtorName = "SAIRAJ TRANSPORT";
            await vm.SaveEntryCommand.ExecuteAsync(null);
            Assert.True(vm.IsSaved, vm.StatusMessage);
            Assert.Equal("SAIRAJ TRANSPORT", vm.DebtorRepayments[0].DebtorName);
        }

        // Verify single in-place update preserving [Sub:...] lineage + adding normalized [Entry:...]
        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var rows = await db.CreditorRepayments.ToListAsync();
            Assert.Single(rows);
            Assert.Equal(subRepId, rows[0].CreditorRepaymentId);
            Assert.Equal("SAIRAJ TRANSPORT", rows[0].CreditorName);
            Assert.Contains($"[Entry:{entryId}:0]", rows[0].ChequeNo ?? "");
            Assert.Contains($"[Sub:{submissionId:N}:0]", rows[0].ChequeNo ?? "");
        }

        // Reopen with a brand-new ViewModel: authoritative DB must override stale OriginalDataJson
        var reloadedRes = await dsmRepo.GetFullEntryAsync(entryId);
        Assert.True(reloadedRes.Success);
        using (var reopenVm = new DsmEntryViewModel(_serviceProvider))
        {
            await reopenVm.HydrateFromEntryAsync(reloadedRes.Data!);
            Assert.Single(reopenVm.DebtorRepayments);
            Assert.Equal(subRepId, reopenVm.DebtorRepayments[0].CreditorRepaymentId);
            Assert.Equal("SAIRAJ TRANSPORT", reopenVm.DebtorRepayments[0].DebtorName);
        }

        using var finalVm = new FinalCalculationViewModel();
        finalVm.SelectedDate = testDate;
        finalVm.SelectedShift = "A";
        await finalVm.RefreshCommand.ExecuteAsync(null);
        Assert.Single(finalVm.CurrentReport!.DebtorRepayments);
        Assert.Equal("SAIRAJ TRANSPORT", finalVm.CurrentReport.DebtorRepayments[0].CreditorName);
        Assert.Equal(895m, finalVm.CurrentReport.DebtorRepayments[0].Amount);
    }

    [Fact]
    public async Task TestC_RepaymentRowRemoval_DeletesOnlyEntryOwnedRecord_PreservesUnrelatedAndClearedAudit()
    {
        var testDate = DateTime.Today;
        await SeedCreditorsAsync("RAJLAXMI TRANSPORT", "SAIRAJ TRANSPORT");
        var submissionId = Guid.NewGuid();
        int entryId;
        int ownedRepId;
        int otherEntryRepId;
        int ambiguousUntaggedId;

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var shift = new Shift { ShiftDate = testDate, ShiftType = "A" };
            db.Shifts.Add(shift);
            await db.SaveChangesAsync();

            var entry = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                DsmName = "DSM Own",
                PumpId = 1,
                GrossSales = 10000m,
                TotalCollection = 10000m
            };
            db.DsmEntries.Add(entry);
            await db.SaveChangesAsync();
            entryId = entry.DsmEntryId;

            db.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = entryId, NozzleNumber = 1, FuelType = "MS-I", OpeningReading = 1000, ClosingReading = 1100, Rate = 100, SaleLitres = 100, Amount = 10000 },
                new NozzleReading { DsmEntryId = entryId, NozzleNumber = 3, FuelType = "HSD", OpeningReading = 500, ClosingReading = 500, Rate = 90, SaleLitres = 0, Amount = 0 });
            db.PaymentCollections.Add(new PaymentCollection { DsmEntryId = entryId, PhonePeMorning = 4000 });
            db.CashDenominations.Add(new CashDenomination { DsmEntryId = entryId, CashType = "Cash2", Denom500 = 12, TotalAmount = 6000 });

            var owned = new CreditorRepayment
            {
                RepaymentDate = testDate,
                CreditorName = "RAJLAXMI TRANSPORT",
                PaymentMode = "Cash",
                Amount = 895.0,
                ShiftNumber = "A",
                ChequeNo = $"[Sub:{submissionId:N}:0] DSM:DSM Own | Owned row"
            };
            var otherEntry = new CreditorRepayment
            {
                RepaymentDate = testDate,
                CreditorName = "RAJLAXMI TRANSPORT",
                PaymentMode = "Cash",
                Amount = 895.0,
                ShiftNumber = "A",
                ChequeNo = "[Entry:999999:0] DSM:OtherDSM | Belongs to another entry"
            };
            var ambiguousUntagged = new CreditorRepayment
            {
                RepaymentDate = testDate,
                CreditorName = "AMBIGUOUS DEBTOR",
                PaymentMode = "Cash",
                Amount = 400.0,
                ShiftNumber = "A",
                ChequeNo = "DSM:DSM Own | Ambiguous untagged"
            };
            db.CreditorRepayments.AddRange(owned, otherEntry, ambiguousUntagged);
            await db.SaveChangesAsync();

            ownedRepId = owned.CreditorRepaymentId;
            otherEntryRepId = otherEntry.CreditorRepaymentId;
            ambiguousUntaggedId = ambiguousUntagged.CreditorRepaymentId;

            db.DsmApprovalAudits.Add(new DsmApprovalAudit
            {
                SubmissionId = submissionId,
                ApprovedBy = "Admin",
                ApprovedAt = DateTime.Now,
                OriginalDataJson = JsonConvert.SerializeObject(new
                {
                    debtorRepayments = new[] { new { DebtorName = "RAJLAXMI TRANSPORT", Amount = 895.0, PaymentMode = "Cash", Notes = "Owned row" } }
                }),
                ApprovedDataJson = JsonConvert.SerializeObject(new { DsmEntryId = entryId, ShiftId = shift.ShiftId }),
                Remarks = "Approved as-is."
            });
            await db.SaveChangesAsync();
        }

        var dsmRepo = _serviceProvider.GetRequiredService<IDsmEntryRepository>();
        var loaded = (await dsmRepo.GetFullEntryAsync(entryId)).Data!;

        using (var vm = new DsmEntryViewModel(_serviceProvider))
        {
            await vm.HydrateFromEntryAsync(loaded);
            Assert.Single(vm.DebtorRepayments);
            Assert.Equal(ownedRepId, vm.DebtorRepayments[0].CreditorRepaymentId);

            vm.RemoveDebtorRepaymentCommand.Execute(vm.DebtorRepayments[0]);
            Assert.Empty(vm.DebtorRepayments);

            await vm.SaveEntryCommand.ExecuteAsync(null);
            Assert.True(vm.IsSaved, vm.StatusMessage);
        }

        using (var db = _serviceProvider.GetRequiredService<FuelProDbContext>())
        {
            var remainingIds = await db.CreditorRepayments.Select(r => r.CreditorRepaymentId).ToListAsync();
            Assert.DoesNotContain(ownedRepId, remainingIds);
            Assert.Contains(otherEntryRepId, remainingIds);
            Assert.Contains(ambiguousUntaggedId, remainingIds);

            var syncDelete = await db.SyncChangeLogs
                .AnyAsync(s => s.TableName == "CreditorRepayments"
                               && (s.Operation == "DELETE" || s.Operation == "Delete")
                               && s.RecordId == ownedRepId);
            Assert.True(syncDelete, "Deleted repayment must record SyncChangeLog Delete tombstone/log.");
        }

        // Reopen cleared audited entry: [RepaymentsCleared] must prevent resurrection from OriginalDataJson
        var reopened = (await dsmRepo.GetFullEntryAsync(entryId)).Data!;
        using (var reopenVm = new DsmEntryViewModel(_serviceProvider))
        {
            await reopenVm.HydrateFromEntryAsync(reopened);
            Assert.Empty(reopenVm.DebtorRepayments);
        }

        using var finalVm = new FinalCalculationViewModel();
        finalVm.SelectedDate = testDate;
        finalVm.SelectedShift = "A";
        await finalVm.RefreshCommand.ExecuteAsync(null);
        Assert.DoesNotContain(finalVm.DebtorRepayments, r => r.CreditorRepaymentId == ownedRepId);
    }

    [Fact]
    public async Task TestD_MultipleRepaymentRows_RetainIdentities_Indexes_AndIsolateSingleRowEdit()
    {
        var testDate = DateTime.Today;
        await SeedCreditorsAsync("RAJLAXMI TRANSPORT", "SAIRAJ TRANSPORT", "VIKAS TRANSPORT");

        using var vm = CreateConfiguredVm(testDate, "B", "DSM Multi");
        vm.Cash2.Denom500 = 12;
        vm.PhonePeMorning = 4000;

        vm.DebtorRepayments.Add(new DsmDebtorRepaymentRow
        {
            DebtorName = "RAJLAXMI TRANSPORT",
            PaymentMode = "Cash",
            Amount = 500.0,
            Notes = "Row zero"
        });
        vm.DebtorRepayments.Add(new DsmDebtorRepaymentRow
        {
            DebtorName = "VIKAS TRANSPORT",
            PaymentMode = "PhonePe",
            Amount = 750.0,
            Notes = "Row one"
        });

        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);
        Assert.Equal(2, vm.DebtorRepayments.Count);

        int id0 = vm.DebtorRepayments[0].CreditorRepaymentId;
        int id1 = vm.DebtorRepayments[1].CreditorRepaymentId;
        int entryId = vm.EditingEntryId!.Value;
        Assert.True(id0 > 0);
        Assert.True(id1 > 0);
        Assert.NotEqual(id0, id1);

        // Edit only row 0 debtor name
        vm.DebtorRepayments[0].DebtorName = "SAIRAJ TRANSPORT";
        await vm.SaveEntryCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaved, vm.StatusMessage);

        Assert.Equal(id0, vm.DebtorRepayments[0].CreditorRepaymentId);
        Assert.Equal("SAIRAJ TRANSPORT", vm.DebtorRepayments[0].DebtorName);
        Assert.Equal(id1, vm.DebtorRepayments[1].CreditorRepaymentId);
        Assert.Equal("VIKAS TRANSPORT", vm.DebtorRepayments[1].DebtorName);

        using var db = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var rows = await db.CreditorRepayments.OrderBy(r => r.CreditorRepaymentId).ToListAsync();
        Assert.Equal(2, rows.Count);

        var row0 = rows.Single(r => r.CreditorRepaymentId == id0);
        var row1 = rows.Single(r => r.CreditorRepaymentId == id1);

        Assert.Equal("SAIRAJ TRANSPORT", row0.CreditorName);
        Assert.Equal(500.0, row0.Amount, 2);
        Assert.Equal("Cash", row0.PaymentMode);
        Assert.Contains($"[Entry:{entryId}:0]", row0.ChequeNo ?? "");

        Assert.Equal("VIKAS TRANSPORT", row1.CreditorName);
        Assert.Equal(750.0, row1.Amount, 2);
        Assert.Equal("PhonePe", row1.PaymentMode);
        Assert.Contains($"[Entry:{entryId}:1]", row1.ChequeNo ?? "");
    }

    [Fact]
    public async Task TestE_SaveNotifications_FireStrictlyAfterRepaymentCommit_AndRefreshReportsCleanly()
    {
        var testDate = DateTime.Today;
        await SeedCreditorsAsync("RAJLAXMI TRANSPORT", "SAIRAJ TRANSPORT");

        using var vm = CreateConfiguredVm(testDate, "A", "DSM Notify");
        vm.DebtorRepayments.Add(new DsmDebtorRepaymentRow
        {
            DebtorName = "RAJLAXMI TRANSPORT",
            PaymentMode = "Cash",
            Amount = 895.0,
            Notes = "Initial"
        });

        var observedNamesAtDsmEntryChanged = new List<List<string>>();
        void OnDsmEntryChanged()
        {
            using var inspectDb = _serviceProvider.GetRequiredService<FuelProDbContext>();
            var names = inspectDb.CreditorRepayments
                .AsNoTracking()
                .OrderBy(r => r.CreditorRepaymentId)
                .Select(r => r.CreditorName)
                .ToList();
            observedNamesAtDsmEntryChanged.Add(names);
        }

        DsmEntryService.DsmEntryChanged += OnDsmEntryChanged;
        try
        {
            await vm.SaveEntryCommand.ExecuteAsync(null);
            Assert.True(vm.IsSaved, vm.StatusMessage);

            vm.DebtorRepayments[0].DebtorName = "SAIRAJ TRANSPORT";
            await vm.SaveEntryCommand.ExecuteAsync(null);
            Assert.True(vm.IsSaved, vm.StatusMessage);
        }
        finally
        {
            DsmEntryService.DsmEntryChanged -= OnDsmEntryChanged;
        }

        // Strictly 1 DsmEntryChanged per SaveEntryAsync, AND DB repayments are already committed when it fires
        Assert.Equal(2, observedNamesAtDsmEntryChanged.Count);
        Assert.Equal(new[] { "RAJLAXMI TRANSPORT" }, observedNamesAtDsmEntryChanged[0]);
        Assert.Equal(new[] { "SAIRAJ TRANSPORT" }, observedNamesAtDsmEntryChanged[1]);

        Assert.Equal("SAIRAJ TRANSPORT", vm.DebtorRepayments[0].DebtorName);
        Assert.False(vm.IsDirty);

        using var finalVm = new FinalCalculationViewModel();
        finalVm.SelectedDate = testDate;
        finalVm.SelectedShift = "A";
        await finalVm.RefreshCommand.ExecuteAsync(null);
        Assert.Single(finalVm.DebtorRepayments);
        Assert.Equal("SAIRAJ TRANSPORT", finalVm.DebtorRepayments[0].CreditorName);

        using var dayVm = new DayTotalViewModel();
        dayVm.SelectedPreset = "Custom";
        dayVm.StartDate = testDate;
        dayVm.EndDate = testDate;
        await dayVm.RefreshCommand.ExecuteAsync(null);
        Assert.Single(dayVm.DebtorRepayments);
        Assert.Equal("SAIRAJ TRANSPORT", dayVm.DebtorRepayments[0].CreditorName);
    }

    [Fact]
    public void RepaymentIdentityHelper_TagParsingAndNormalization_PreservesSubAndUserNotes()
    {
        var subId = Guid.NewGuid();
        string raw = $"[Sub:{subId:N}:0] (Morning recovery)";
        Assert.True(RepaymentIdentityHelper.MatchesSubmission(raw, subId, 0));
        Assert.True(RepaymentIdentityHelper.MatchesSubmissionAnyIndex(raw, subId));
        Assert.False(RepaymentIdentityHelper.MatchesEntryAnyIndex(raw, 42));
        Assert.Equal("Morning recovery", RepaymentIdentityHelper.ExtractUserNotes(raw));

        string normalized = RepaymentIdentityHelper.BuildNormalizedChequeNo("Morning recovery", "Ramesh", 42, subId, 0);
        Assert.True(normalized.Length <= 100);
        Assert.True(RepaymentIdentityHelper.MatchesEntry(normalized, 42, 0));
        Assert.True(RepaymentIdentityHelper.MatchesSubmission(normalized, subId, 0));
        Assert.Contains("DSM: Ramesh", normalized);
        Assert.Contains("Morning recovery", normalized);
    }
}
