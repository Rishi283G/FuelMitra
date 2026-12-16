using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.AppMigration;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.UI;
using FuelPro.UI.Printing;
using FuelPro.UI.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class DsmPersonalLedgerRegressionTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<FuelProDbContext> _options;

    public DsmPersonalLedgerRegressionTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var context = new FuelProDbContext(_options);
        context.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _connection.Dispose();
    }

    private FuelProDbContext CreateContext() => new FuelProDbContext(_options);

    private async Task<Shift> CreateShiftAsync(FuelProDbContext context, DateTime date, string shiftType = "A")
    {
        var shift = new Shift
        {
            ShiftDate = date.Date,
            ShiftType = shiftType,
            CreatedAt = date
        };
        context.Shifts.Add(shift);
        await context.SaveChangesAsync();
        return shift;
    }

    private async Task<DsmEntry> CreateDsmEntryAsync(FuelProDbContext context, Shift shift, string dsmName, int pumpId = 1, decimal mismatch = 0m)
    {
        var entry = new DsmEntry
        {
            ShiftId = shift.ShiftId,
            DsmName = dsmName,
            PumpId = pumpId,
            Mismatch = mismatch,
            CreatedAt = shift.ShiftDate
        };
        context.DsmEntries.Add(entry);
        await context.SaveChangesAsync();
        return entry;
    }

    private IServiceProvider BuildViewModelServiceProvider(object? previousAppServices = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(opts => opts.UseSqlite(_connection), ServiceLifetime.Transient);
        services.AddScoped<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());

        services.AddTransient<ISettingsRepository, SettingsRepository>();
        services.AddTransient<IUserRepository, UserRepository>();
        services.AddTransient<IDsmEntryRepository, DsmEntryRepository>();
        services.AddTransient<INozzleReadingRepository, NozzleReadingRepository>();
        services.AddTransient<IDebitEntryRepository, DebitEntryRepository>();
        services.AddTransient<IPaymentRepository, PaymentRepository>();
        services.AddTransient<ITestingEntryRepository, TestingEntryRepository>();
        services.AddTransient<IExpenseRepository, ExpenseRepository>();
        services.AddTransient<ICashDenominationRepository, CashDenominationRepository>();
        services.AddTransient<IDsmPersonalDebtorRepository, DsmPersonalDebtorRepository>();
        services.AddTransient<IShiftRepository, ShiftRepository>();
        services.AddTransient<IOpeningBalanceRepository, OpeningBalanceRepository>();
        services.AddTransient<ICreditorRepository, CreditorRepository>();

        services.AddSingleton<IShiftCycleService, ShiftCycleService>();
        services.AddSingleton<IShiftAggregationService, ShiftAggregationService>();
        services.AddSingleton<IFeatureToggleService, FeatureToggleService>();
        services.AddSingleton<ICollectionTypeService, CollectionTypeService>();
        services.AddTransient<ICredentialFileService>(_ =>
            new LocalCredentialFileService(Path.Combine(Path.GetTempPath(), $"fuelpro_test_creds_{Guid.NewGuid():N}")));
        services.AddSingleton<AuthService>();
        services.AddTransient<IAuditLogService, AuditLogService>();
        services.AddTransient<IDsmCalculationService, DsmCalculationService>();
        services.AddTransient<IOwnerCalculationService, OwnerCalculationService>();
        services.AddTransient<IReportService, ReportService>();
        services.AddTransient<PrintService>();
        services.AddTransient<ExcelExportService>();
        services.AddTransient<DsmPersonalDebtorViewModel>();
        services.AddTransient<DsmPerformanceViewModel>();

        var sp = services.BuildServiceProvider();
        typeof(App).GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, sp);
        return sp;
    }

    [Fact]
    public async Task Scenario01_DsmNamesWithDifferentCapitalization_MatchedConsistently()
    {
        using var context = CreateContext();
        context.DsmUsers.AddRange(
            new DsmUser { FullName = "RUGVED BHISE", EmployeeCode = "EMP01", MobileNumber = "9000000001" },
            new DsmUser { FullName = "SUVARNA SHELKE", EmployeeCode = "EMP02", MobileNumber = "9000000002" });

        context.DsmPersonalDebtors.AddRange(
            new DsmPersonalDebtor { DsmName = "RUGVED BHISE", Date = new DateTime(2026, 11, 1), Amount = 3301.3806, EntryType = "Operational", Remarks = "Auto Shift Shortage" },
            new DsmPersonalDebtor { DsmName = "Rugved Bhise", Date = new DateTime(2026, 10, 21), Amount = 712.8822, EntryType = "Operational", Remarks = "Auto Shift Shortage" },
            new DsmPersonalDebtor { DsmName = "rugved bhise", Date = new DateTime(2026, 10, 24), Amount = 11.7809, EntryType = "Operational", Remarks = "Auto Shift Shortage" },
            new DsmPersonalDebtor { DsmName = "SUVARNA SHELKE", Date = new DateTime(2026, 11, 2), Amount = 13.1490, EntryType = "Operational", Remarks = "Auto Shift Shortage" },
            new DsmPersonalDebtor { DsmName = "Suvarna Shelke", Date = new DateTime(2026, 10, 19), Amount = 4.8178, EntryType = "Operational", Remarks = "Auto Shift Shortage" },
            new DsmPersonalDebtor { DsmName = "suvarna shelke", Date = new DateTime(2026, 10, 22), Amount = 0.4878, EntryType = "Operational", Remarks = "Auto Shift Shortage" });
        await context.SaveChangesAsync();

        var summaries = await DsmPersonalLedgerHelper.LoadSummariesAsync(context);
        var rugvedSummary = summaries.Single(s => s.DsmName.Equals("RUGVED BHISE", StringComparison.OrdinalIgnoreCase));
        var suvarnaSummary = summaries.Single(s => s.DsmName.Equals("SUVARNA SHELKE", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(4026.0437, rugvedSummary.TotalBorrowed, precision: 4);
        Assert.Equal(18.4546, suvarnaSummary.TotalBorrowed, precision: 4);

        var rugvedLedger = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, "RUGVED BHISE", new DateTime(2026, 10, 1), new DateTime(2026, 12, 31));
        Assert.Equal(3, rugvedLedger.TransactionCount);
        Assert.Equal(4026.0437, rugvedLedger.TotalBorrowed, precision: 4);
        Assert.Equal(4026.0437, rugvedLedger.ClosingOutstanding, precision: 4);

        var suvarnaLedger = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, "SUVARNA SHELKE", new DateTime(2026, 10, 1), new DateTime(2026, 12, 31));
        Assert.Equal(3, suvarnaLedger.TransactionCount);
        Assert.Equal(18.4546, suvarnaLedger.TotalBorrowed, precision: 4);
        Assert.Equal(18.4546, suvarnaLedger.ClosingOutstanding, precision: 4);
    }

    [Fact]
    public async Task Scenario02_DsmNamesWithLeadingAndTrailingWhitespace_MatchedConsistently()
    {
        using var context = CreateContext();
        context.DsmUsers.Add(new DsmUser { FullName = "  RUGVED BHISE  ", EmployeeCode = "EMP03", MobileNumber = "9000000003" });
        context.DsmPersonalDebtors.AddRange(
            new DsmPersonalDebtor { DsmName = "RUGVED BHISE", Date = new DateTime(2026, 10, 10), Amount = 100, EntryType = "Operational", Remarks = "Entry 1" },
            new DsmPersonalDebtor { DsmName = "  Rugved Bhise", Date = new DateTime(2026, 10, 12), Amount = 250, EntryType = "Operational", Remarks = "Entry 2" },
            new DsmPersonalDebtor { DsmName = "rugved bhise   ", Date = new DateTime(2026, 10, 15), Amount = 50, EntryType = "Operational", Remarks = "Entry 3" });
        await context.SaveChangesAsync();

        var summaries = await DsmPersonalLedgerHelper.LoadSummariesAsync(context);
        var matching = summaries.Where(s => s.DsmName.Equals("RUGVED BHISE", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Single(matching);
        Assert.Equal(400.0, matching[0].TotalBorrowed, precision: 2);

        var ledger = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, "  RUGVED BHISE  ", new DateTime(2026, 10, 1), new DateTime(2026, 10, 31));
        Assert.Equal(3, ledger.TransactionCount);
        Assert.Equal(400.0, ledger.TotalBorrowed, precision: 2);
        Assert.Equal(400.0, ledger.ClosingOutstanding, precision: 2);
    }

    [Fact]
    public async Task Scenario03_OpeningBalanceEffectiveBeforePeriod_RollsIntoOpeningBalance()
    {
        using var context = CreateContext();
        var repo = new OpeningBalanceRepository(context);
        string dsm = "RAMESH PATIL";

        await repo.SaveOpeningBalanceAsync(new OpeningBalance
        {
            EntityType = "DsmLoss",
            EntityIdentifier = dsm,
            Amount = 8000,
            OpeningDate = new DateTime(2026, 9, 1)
        });

        var op = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 9, 5), Amount = 500, EntryType = "Operational", Remarks = "Prior short" };
        context.DsmPersonalDebtors.Add(op);
        await context.SaveChangesAsync();

        context.DsmPersonalDebtorRepayments.Add(new DsmPersonalDebtorRepayment
        {
            DsmPersonalDebtorId = op.Id,
            Date = new DateTime(2026, 9, 8),
            Amount = 200,
            PaymentMethod = "Cash",
            Source = "OwnerPayroll"
        });
        await context.SaveChangesAsync();

        var result = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 9, 10), new DateTime(2026, 9, 30));

        Assert.Single(result.Rows);
        Assert.Equal("OpeningBalance", result.Rows[0].TransactionType);
        Assert.Equal(new DateTime(2026, 9, 10), result.Rows[0].Date);
        Assert.Equal(8300, result.Rows[0].RunningBalance, precision: 2);
        Assert.Equal(8300, result.OpeningBalance, precision: 2);
        Assert.Equal(0, result.TotalBorrowed, precision: 2);
        Assert.Equal(0, result.TotalRepaid, precision: 2);
        Assert.Equal(8300, result.ClosingOutstanding, precision: 2);
    }

    [Fact]
    public async Task Scenario04_OpeningBalanceEffectiveInsidePeriod_ShownChronologicallyOnEffectiveDate()
    {
        using var context = CreateContext();
        var repo = new OpeningBalanceRepository(context);
        string dsm = "KIRAN MORE";

        context.DsmPersonalDebtors.Add(new DsmPersonalDebtor
        {
            DsmName = dsm,
            Date = new DateTime(2026, 9, 5),
            Amount = 500,
            EntryType = "Operational",
            Remarks = "Early shortage"
        });
        await context.SaveChangesAsync();

        await repo.SaveOpeningBalanceAsync(new OpeningBalance
        {
            EntityType = "DsmLoss",
            EntityIdentifier = dsm,
            Amount = 8000,
            OpeningDate = new DateTime(2026, 9, 10),
            Notes = "Historical balance"
        });

        var borrowAfter = new DsmPersonalDebtor
        {
            DsmName = dsm,
            Date = new DateTime(2026, 9, 12),
            Amount = 3000,
            EntryType = "Operational",
            Remarks = "Late shortage"
        };
        context.DsmPersonalDebtors.Add(borrowAfter);
        await context.SaveChangesAsync();

        context.DsmPersonalDebtorRepayments.Add(new DsmPersonalDebtorRepayment
        {
            DsmPersonalDebtorId = borrowAfter.Id,
            Date = new DateTime(2026, 9, 18),
            Amount = 1000,
            PaymentMethod = "Cash",
            Source = "OwnerPayroll"
        });
        await context.SaveChangesAsync();

        var result = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 9, 1), new DateTime(2026, 9, 30));

        // Chronological check: 05-Sep Borrow (500) -> 10-Sep OpeningBalance (8500) -> 12-Sep Borrow (11500) -> 18-Sep Repayment (10500)
        Assert.Equal(4, result.Rows.Count);
        Assert.Equal(new DateTime(2026, 9, 5), result.Rows[0].Date.Date);
        Assert.Equal(500, result.Rows[0].RunningBalance, precision: 2);

        Assert.Equal("OpeningBalance", result.Rows[1].TransactionType);
        Assert.Equal(new DateTime(2026, 9, 10), result.Rows[1].Date.Date);
        Assert.Equal(8500, result.Rows[1].RunningBalance, precision: 2);

        Assert.Equal(new DateTime(2026, 9, 12), result.Rows[2].Date.Date);
        Assert.Equal(11500, result.Rows[2].RunningBalance, precision: 2);

        Assert.Equal(new DateTime(2026, 9, 18), result.Rows[3].Date.Date);
        Assert.Equal(10500, result.Rows[3].RunningBalance, precision: 2);

        Assert.Equal(8000, result.OpeningBalance, precision: 2);
        Assert.Equal(3500, result.TotalBorrowed, precision: 2);
        Assert.Equal(1000, result.TotalRepaid, precision: 2);
        Assert.Equal(10500, result.ClosingOutstanding, precision: 2);
        Assert.Equal(result.ClosingOutstanding, result.OpeningBalance + result.TotalBorrowed - result.TotalRepaid, precision: 2);
    }

    [Fact]
    public async Task Scenario05_OpeningBalanceEffectiveAfterPeriod_ExcludedBeforeEffectiveDate()
    {
        using var context = CreateContext();
        var repo = new OpeningBalanceRepository(context);
        string dsm = "VIKAS SHINDE";

        context.DsmPersonalDebtors.Add(new DsmPersonalDebtor
        {
            DsmName = dsm,
            Date = new DateTime(2026, 9, 5),
            Amount = 500,
            EntryType = "Operational",
            Remarks = "Sept shortage"
        });
        await context.SaveChangesAsync();

        await repo.SaveOpeningBalanceAsync(new OpeningBalance
        {
            EntityType = "DsmLoss",
            EntityIdentifier = dsm,
            Amount = 8000,
            OpeningDate = new DateTime(2026, 10, 1)
        });

        var result = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 9, 1), new DateTime(2026, 9, 30));

        Assert.Single(result.Rows);
        Assert.Equal(0, result.OpeningBalance, precision: 2);
        Assert.Equal(500, result.TotalBorrowed, precision: 2);
        Assert.Equal(0, result.TotalRepaid, precision: 2);
        Assert.Equal(500, result.ClosingOutstanding, precision: 2);
    }

    [Fact]
    public async Task Scenario06_RepaymentOnlyPeriod_ReconcilesAccurately()
    {
        using var context = CreateContext();
        string dsm = "BALASAHEB VAIRALE";
        var borrow = new DsmPersonalDebtor
        {
            DsmName = dsm,
            Date = new DateTime(2026, 11, 20),
            Amount = 10664.24,
            EntryType = "Operational",
            Remarks = "Auto Shift Shortage (Pump 3, Shift A)"
        };
        context.DsmPersonalDebtors.Add(borrow);
        await context.SaveChangesAsync();

        context.DsmPersonalDebtorRepayments.Add(new DsmPersonalDebtorRepayment
        {
            DsmPersonalDebtorId = borrow.Id,
            Date = new DateTime(2026, 12, 5),
            Amount = 4000,
            PaymentMethod = "Cash",
            Source = "OwnerPayroll"
        });
        await context.SaveChangesAsync();

        var result = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 12, 1), new DateTime(2026, 12, 31));

        Assert.Equal(10664.24, result.OpeningBalance, precision: 2);
        Assert.Equal(0, result.TotalBorrowed, precision: 2);
        Assert.Equal(4000, result.TotalRepaid, precision: 2);
        Assert.Equal(6664.24, result.ClosingOutstanding, precision: 2);
        Assert.Equal(result.ClosingOutstanding, result.Rows.Last().RunningBalance, precision: 2);
    }

    [Fact]
    public async Task Scenario07_AllHistoryRange_IncludesCompleteHistoryAndMatchesSummary()
    {
        using var context = CreateContext();
        var repo = new OpeningBalanceRepository(context);
        string dsm = "AJAY KADAM";

        await repo.SaveOpeningBalanceAsync(new OpeningBalance
        {
            EntityType = "DsmLoss",
            EntityIdentifier = dsm,
            Amount = 2500,
            OpeningDate = new DateTime(2026, 8, 15)
        });

        var b1 = new DsmPersonalDebtor { DsmName = "ajay kadam", Date = new DateTime(2026, 9, 2), Amount = 1200, EntryType = "Operational", Remarks = "Sept" };
        var b2 = new DsmPersonalDebtor { DsmName = "AJAY KADAM", Date = new DateTime(2026, 11, 10), Amount = 800, EntryType = "Operational", Remarks = "Nov" };
        context.DsmPersonalDebtors.AddRange(b1, b2);
        await context.SaveChangesAsync();

        context.DsmPersonalDebtorRepayments.Add(new DsmPersonalDebtorRepayment
        {
            DsmPersonalDebtorId = b1.Id,
            Date = new DateTime(2026, 10, 5),
            Amount = 1500,
            PaymentMethod = "Cash",
            Source = "OwnerPayroll"
        });
        await context.SaveChangesAsync();

        var (start, end) = await DsmPersonalLedgerHelper.GetAllHistoryRangeAsync(context, dsm);
        Assert.Equal(new DateTime(2026, 8, 15), start);

        var ledger = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, start, end);
        var summary = (await DsmPersonalLedgerHelper.LoadSummariesAsync(context)).Single(s => s.DsmName == dsm);

        Assert.Equal(summary.OpeningBalance, ledger.OpeningBalance, precision: 2);
        Assert.Equal(summary.TotalBorrowed, ledger.TotalBorrowed, precision: 2);
        Assert.Equal(summary.TotalRepaid, ledger.TotalRepaid, precision: 2);
        Assert.Equal(summary.Balance, ledger.ClosingOutstanding, precision: 2);
        Assert.Equal(3000, ledger.ClosingOutstanding, precision: 2);
    }

    [Fact]
    public async Task Scenario08_CurrentMonthRange_RollsPriorMonthsIntoOpeningBalance()
    {
        using var context = CreateContext();
        string dsm = "SANJAY KASALE";
        var today = DateTime.Today;
        var monthStart = new DateTime(today.Year, today.Month, 1);

        var prior = new DsmPersonalDebtor { DsmName = dsm, Date = monthStart.AddDays(-5), Amount = 1000, EntryType = "Operational", Remarks = "Prior" };
        var current = new DsmPersonalDebtor { DsmName = dsm, Date = monthStart, Amount = 250, EntryType = "Operational", Remarks = "Current" };
        context.DsmPersonalDebtors.AddRange(prior, current);
        await context.SaveChangesAsync();

        context.DsmPersonalDebtorRepayments.Add(new DsmPersonalDebtorRepayment
        {
            DsmPersonalDebtorId = prior.Id,
            Date = monthStart.AddDays(-2),
            Amount = 400,
            PaymentMethod = "Cash",
            Source = "OwnerPayroll"
        });
        await context.SaveChangesAsync();

        var result = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, monthStart, today);

        Assert.Equal(600, result.OpeningBalance, precision: 2);
        Assert.Equal(250, result.TotalBorrowed, precision: 2);
        Assert.Equal(0, result.TotalRepaid, precision: 2);
        Assert.Equal(850, result.ClosingOutstanding, precision: 2);
    }

    [Fact]
    public async Task Scenario09_CustomDateRange_AppliesStrictBoundaries()
    {
        using var context = CreateContext();
        string dsm = "ROHIT GARUD";

        var bBefore = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 11, 9), Amount = 500, EntryType = "Operational", Remarks = "Before" };
        var bIn = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 11, 15), Amount = 300, EntryType = "Operational", Remarks = "Inside" };
        var bAfter = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 11, 21), Amount = 700, EntryType = "Operational", Remarks = "After" };
        context.DsmPersonalDebtors.AddRange(bBefore, bIn, bAfter);
        await context.SaveChangesAsync();

        var result = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 11, 10), new DateTime(2026, 11, 20));
        Assert.Equal(500, result.OpeningBalance, precision: 2);
        Assert.Equal(300, result.TotalBorrowed, precision: 2);
        Assert.Equal(0, result.TotalRepaid, precision: 2);
        Assert.Equal(800, result.ClosingOutstanding, precision: 2);

        var invalidRange = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 11, 25), new DateTime(2026, 11, 10));
        Assert.Empty(invalidRange.Rows);
        Assert.Equal(0, invalidRange.ClosingOutstanding, precision: 2);
    }

    [Fact]
    public async Task Scenario10_TransactionsOnExactStartAndEndBoundaryDates_IncludedOnce()
    {
        using var context = CreateContext();
        string dsm = "边界 TEST";

        var dBefore = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 11, 9, 23, 59, 59), Amount = 100, EntryType = "Operational", Remarks = "Prior" };
        var dStartMidnight = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 11, 10, 0, 0, 0), Amount = 200, EntryType = "Operational", Remarks = "Start00" };
        var dStartLate = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 11, 10, 23, 45, 0), Amount = 50, EntryType = "Operational", Remarks = "StartLate" };
        var dEndLate = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 11, 20, 22, 30, 0), Amount = 400, EntryType = "Operational", Remarks = "EndLate" };
        var dAfter = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 11, 21, 0, 0, 1), Amount = 999, EntryType = "Operational", Remarks = "After" };
        context.DsmPersonalDebtors.AddRange(dBefore, dStartMidnight, dStartLate, dEndLate, dAfter);
        await context.SaveChangesAsync();

        context.DsmPersonalDebtorRepayments.AddRange(
            new DsmPersonalDebtorRepayment { DsmPersonalDebtorId = dBefore.Id, Date = new DateTime(2026, 11, 9, 20, 0, 0), Amount = 25, PaymentMethod = "Cash", Source = "OwnerPayroll" },
            new DsmPersonalDebtorRepayment { DsmPersonalDebtorId = dStartMidnight.Id, Date = new DateTime(2026, 11, 10, 18, 0, 0), Amount = 60, PaymentMethod = "Cash", Source = "OwnerPayroll" },
            new DsmPersonalDebtorRepayment { DsmPersonalDebtorId = dEndLate.Id, Date = new DateTime(2026, 11, 20, 23, 59, 0), Amount = 40, PaymentMethod = "Cash", Source = "OwnerPayroll" },
            new DsmPersonalDebtorRepayment { DsmPersonalDebtorId = dAfter.Id, Date = new DateTime(2026, 11, 21, 0, 1, 0), Amount = 500, PaymentMethod = "Cash", Source = "OwnerPayroll" });
        await context.SaveChangesAsync();

        var result = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 11, 10), new DateTime(2026, 11, 20));

        Assert.Equal(75, result.OpeningBalance, precision: 2);    // 100 - 25
        Assert.Equal(650, result.TotalBorrowed, precision: 2);    // 200 + 50 + 400
        Assert.Equal(100, result.TotalRepaid, precision: 2);      // 60 + 40
        Assert.Equal(625, result.ClosingOutstanding, precision: 2); // 75 + 650 - 100
        Assert.Equal(5, result.TransactionCount);                 // 3 borrows + 2 repayments
    }

    [Fact]
    public async Task Scenario11_RepaymentsAssociatedWithOpeningBalanceAnchor_CountedOnceWithoutDoubleCountingOpening()
    {
        using var context = CreateContext();
        var repo = new OpeningBalanceRepository(context);
        string dsm = "SURESH PATIL";

        // Writes BOTH OpeningBalances AND DsmPersonalDebtors anchor
        await repo.SaveOpeningBalanceAsync(new OpeningBalance
        {
            EntityType = "DsmLoss",
            EntityIdentifier = dsm,
            Amount = 10000,
            OpeningDate = new DateTime(2026, 9, 1),
            Notes = "Initial shortage"
        });

        var anchor = await context.DsmPersonalDebtors.FirstAsync(d => d.DsmName == dsm && d.EntryType == "OpeningBalance");
        context.DsmPersonalDebtorRepayments.AddRange(
            new DsmPersonalDebtorRepayment { DsmPersonalDebtorId = anchor.Id, Date = new DateTime(2026, 9, 10), Amount = 2500, PaymentMethod = "Cash", Source = "OwnerPayroll" },
            new DsmPersonalDebtorRepayment { DsmPersonalDebtorId = anchor.Id, Date = new DateTime(2026, 9, 20), Amount = 1500, PaymentMethod = "PhonePe", Source = "ManagerShiftTotal" });
        await context.SaveChangesAsync();

        var summary = (await DsmPersonalLedgerHelper.LoadSummariesAsync(context)).Single(s => s.DsmName == dsm);
        Assert.Equal(10000, summary.OpeningBalance, precision: 2);
        Assert.Equal(0, summary.TotalBorrowed, precision: 2);
        Assert.Equal(4000, summary.TotalRepaid, precision: 2);
        Assert.Equal(6000, summary.Balance, precision: 2);

        var ledger = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 9, 1), new DateTime(2026, 9, 30));
        Assert.Equal(10000, ledger.OpeningBalance, precision: 2);
        Assert.Equal(0, ledger.TotalBorrowed, precision: 2);
        Assert.Equal(4000, ledger.TotalRepaid, precision: 2);
        Assert.Equal(6000, ledger.ClosingOutstanding, precision: 2);
        Assert.Single(ledger.Rows.Where(r => r.TransactionType == "OpeningBalance"));
    }

    [Fact]
    public async Task Scenario12_DeactivatedOpeningBalanceAnchor_ZeroesOpeningAndPreservesRepayments()
    {
        using var context = CreateContext();
        var repo = new OpeningBalanceRepository(context);
        string dsm = "AMOL RATHOD";

        var savedOb = await repo.SaveOpeningBalanceAsync(new OpeningBalance
        {
            EntityType = "DsmLoss",
            EntityIdentifier = dsm,
            Amount = 8000,
            OpeningDate = new DateTime(2026, 9, 1)
        });
        Assert.True(savedOb.Success);

        var anchor = await context.DsmPersonalDebtors.FirstAsync(d => d.DsmName == dsm && d.EntryType == "OpeningBalance");
        context.DsmPersonalDebtorRepayments.Add(new DsmPersonalDebtorRepayment
        {
            DsmPersonalDebtorId = anchor.Id,
            Date = new DateTime(2026, 9, 10),
            Amount = 1500,
            PaymentMethod = "Cash",
            Source = "OwnerPayroll"
        });
        context.DsmPersonalDebtors.Add(new DsmPersonalDebtor
        {
            DsmName = dsm,
            Date = new DateTime(2026, 9, 12),
            Amount = 3000,
            EntryType = "Operational",
            Remarks = "Shift Shortage"
        });
        await context.SaveChangesAsync();

        var deact = await repo.DeactivateOpeningBalanceAsync(savedOb.Data!.OpeningBalanceId);
        Assert.True(deact.Success);

        var summary = (await DsmPersonalLedgerHelper.LoadSummariesAsync(context)).Single(s => s.DsmName == dsm);
        var ledger = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 9, 1), new DateTime(2026, 9, 30));

        Assert.Equal(0, summary.OpeningBalance, precision: 2);
        Assert.Equal(3000, summary.TotalBorrowed, precision: 2);
        Assert.Equal(1500, summary.TotalRepaid, precision: 2);
        Assert.Equal(1500, summary.Balance, precision: 2);

        Assert.Equal(summary.OpeningBalance, ledger.OpeningBalance, precision: 2);
        Assert.Equal(summary.TotalBorrowed, ledger.TotalBorrowed, precision: 2);
        Assert.Equal(summary.TotalRepaid, ledger.TotalRepaid, precision: 2);
        Assert.Equal(summary.Balance, ledger.ClosingOutstanding, precision: 2);
        Assert.DoesNotContain(ledger.Rows, r => r.TransactionType == "OpeningBalance");
    }

    [Fact]
    public async Task Scenario13_RepaymentDisplay_DoesNotCopyParentRemarksOrFabricate()
    {
        using var context = CreateContext();
        var shift = await CreateShiftAsync(context, new DateTime(2026, 11, 30), "B");
        var parent = new DsmPersonalDebtor
        {
            DsmName = "BALASAHEB VAIRALE",
            Date = new DateTime(2026, 11, 20),
            Amount = 10000,
            EntryType = "Operational",
            Remarks = "Auto Shift Shortage (Pump 3, Shift A)"
        };
        context.DsmPersonalDebtors.Add(parent);
        await context.SaveChangesAsync();

        context.DsmPersonalDebtorRepayments.AddRange(
            new DsmPersonalDebtorRepayment
            {
                DsmPersonalDebtorId = parent.Id,
                ShiftId = shift.ShiftId,
                Date = new DateTime(2026, 11, 30),
                Amount = 4000,
                PaymentMethod = "Cash",
                Source = "OwnerPayroll"
            },
            new DsmPersonalDebtorRepayment
            {
                DsmPersonalDebtorId = parent.Id,
                Date = new DateTime(2026, 12, 1),
                Amount = 1000,
                PaymentMethod = "Cheque",
                CardTid = "CHQ-7788",
                Source = ""
            });
        await context.SaveChangesAsync();

        var ledger = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, "BALASAHEB VAIRALE", new DateTime(2026, 11, 30), new DateTime(2026, 12, 5));
        var repayments = ledger.Rows.Where(r => r.TransactionType == "Repayment").ToList();

        Assert.Equal(2, repayments.Count);
        Assert.Equal("Repayment via Cash", repayments[0].Description);
        Assert.Equal("B", repayments[0].Shift);
        Assert.Equal("OwnerPayroll", repayments[0].Remarks);
        Assert.DoesNotContain("Shortage", repayments[0].Remarks ?? "", StringComparison.OrdinalIgnoreCase);

        Assert.Equal("Repayment via Cheque (Cheque No: CHQ-7788)", repayments[1].Description);
        Assert.Null(repayments[1].Remarks);
    }

    [Fact]
    public async Task Scenario14_FooterReconciliation_EqualsLastRunningBalanceAndSummary()
    {
        using var context = CreateContext();
        var repo = new OpeningBalanceRepository(context);
        string dsm = "NIRJALA GAVADE";

        await repo.SaveOpeningBalanceAsync(new OpeningBalance
        {
            EntityType = "DsmLoss",
            EntityIdentifier = dsm,
            Amount = 4500.25,
            OpeningDate = new DateTime(2026, 10, 10)
        });
        var anchor = await context.DsmPersonalDebtors.FirstAsync(d => d.DsmName == dsm && d.EntryType == "OpeningBalance");

        var b1 = new DsmPersonalDebtor { DsmName = dsm, Date = new DateTime(2026, 10, 5), Amount = 1200.50, EntryType = "Operational", Remarks = "Prior to OB" };
        var b2 = new DsmPersonalDebtor { DsmName = "nirjala gavade", Date = new DateTime(2026, 10, 20), Amount = 300.75, EntryType = "Operational", Remarks = "After OB" };
        context.DsmPersonalDebtors.AddRange(b1, b2);
        await context.SaveChangesAsync();

        context.DsmPersonalDebtorRepayments.AddRange(
            new DsmPersonalDebtorRepayment { DsmPersonalDebtorId = b1.Id, Date = new DateTime(2026, 10, 8), Amount = 200.00, PaymentMethod = "Cash", Source = "OwnerPayroll" },
            new DsmPersonalDebtorRepayment { DsmPersonalDebtorId = anchor.Id, Date = new DateTime(2026, 10, 25), Amount = 1000.50, PaymentMethod = "PhonePe", CardTid = "T1", CardBatch = "B1", Source = "ManagerShiftTotal" });
        await context.SaveChangesAsync();

        var summary = (await DsmPersonalLedgerHelper.LoadSummariesAsync(context)).Single(s => s.DsmName == dsm);
        var result = await DsmPersonalLedgerHelper.BuildLedgerAsync(context, dsm, new DateTime(2026, 10, 1), new DateTime(2026, 10, 31));

        Assert.Equal(result.ClosingOutstanding, result.OpeningBalance + result.TotalBorrowed - result.TotalRepaid, precision: 4);
        Assert.Equal(result.ClosingOutstanding, result.Rows.Last().RunningBalance, precision: 4);
        Assert.Equal(summary.Balance, result.ClosingOutstanding, precision: 4);

        double expectedRunning = 0;
        foreach (var row in result.Rows)
        {
            expectedRunning += row.Debit - row.Credit;
            Assert.Equal(expectedRunning, row.RunningBalance, precision: 4);
        }
    }

    [Fact]
    public async Task Scenario15_AdminAndOwnerViewModels_ProduceIdenticalFinancialResults()
    {
        var previousServices = typeof(App).GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
        try
        {
            using var setupContext = CreateContext();
            var repo = new OpeningBalanceRepository(setupContext);
            var shift = await CreateShiftAsync(setupContext, new DateTime(2026, 11, 15), "C");
            var entry = await CreateDsmEntryAsync(setupContext, shift, "RUGVED BHISE", pumpId: 5);

            await repo.SaveOpeningBalanceAsync(new OpeningBalance
            {
                EntityType = "DsmLoss",
                EntityIdentifier = "RUGVED BHISE",
                Amount = 5000,
                OpeningDate = new DateTime(2026, 10, 1)
            });

            setupContext.DsmUsers.Add(new DsmUser { FullName = "RUGVED BHISE", EmployeeCode = "EMP04", MobileNumber = "9000000004" });
            setupContext.DsmProfiles.Add(new DsmProfile { DsmName = "PROFILE ONLY DSM" });

            var b1 = new DsmPersonalDebtor { DsmName = "Rugved Bhise", Date = new DateTime(2026, 10, 21), Amount = 712.88, EntryType = "Operational", Remarks = "Auto Shift Shortage (Pump 5, Shift A)" };
            var b2 = new DsmPersonalDebtor { DsmEntryId = entry.DsmEntryId, DsmName = "  RUGVED BHISE  ", Date = new DateTime(2026, 11, 15), Amount = 100.00, EntryType = "Operational", Remarks = "Auto Shift Shortage (Pump 5, Shift C)" };
            setupContext.DsmPersonalDebtors.AddRange(b1, b2);
            await setupContext.SaveChangesAsync();

            setupContext.DsmPersonalDebtorRepayments.Add(new DsmPersonalDebtorRepayment
            {
                DsmPersonalDebtorId = b2.Id,
                ShiftId = shift.ShiftId,
                Date = new DateTime(2026, 11, 20),
                Amount = 1200.00,
                PaymentMethod = "Cash",
                Source = "OwnerPayroll"
            });
            await setupContext.SaveChangesAsync();

            var sp = BuildViewModelServiceProvider(previousServices);
            using var adminVm = sp.GetRequiredService<DsmPersonalDebtorViewModel>();
            var ownerVm = sp.GetRequiredService<DsmPerformanceViewModel>();

            // Wait for constructor-triggered background loads to settle before running deterministic assertions
            for (int w = 0; w < 30 && (adminVm.IsLoading || ownerVm.IsLoading); w++)
                await Task.Delay(50);

            await adminVm.LoadDataAsync();
            await ownerVm.LoadPersonalSummariesAsync();

            Assert.Equal(adminVm.DsmSummaries.Count, ownerVm.PersonalDsmSummaries.Count);
            Assert.Contains(ownerVm.PersonalDsmSummaries, s => s.DsmName == "PROFILE ONLY DSM");

            adminVm.SelectedSummary = adminVm.DsmSummaries.Single(s => s.DsmName == "RUGVED BHISE");
            ownerVm.SelectedPersonalSummary = ownerVm.PersonalDsmSummaries.Single(s => s.DsmName == "RUGVED BHISE");

            // Check November 2026 window (opening + Oct borrow rolled into Opening Balance = 5712.88)
            adminVm.LedgerStartDate = new DateTime(2026, 11, 1);
            adminVm.LedgerEndDate = new DateTime(2026, 11, 30);
            ownerVm.PersonalLedgerStartDate = new DateTime(2026, 11, 1);
            ownerVm.PersonalLedgerEndDate = new DateTime(2026, 11, 30);

            await adminVm.LoadLedgerAsync();
            await ownerVm.LoadPersonalLedgerAsync();

            Assert.Equal(adminVm.LedgerOpeningBalance, ownerVm.PersonalLedgerOpeningBalance, precision: 2);
            Assert.Equal(adminVm.LedgerTotalDebt, ownerVm.PersonalLedgerTotalDebt, precision: 2);
            Assert.Equal(adminVm.LedgerTotalRepayments, ownerVm.PersonalLedgerTotalRepayments, precision: 2);
            Assert.Equal(adminVm.LedgerOutstandingBalance, ownerVm.PersonalLedgerOutstandingBalance, precision: 2);
            Assert.Equal(5712.88, adminVm.LedgerOpeningBalance, precision: 2);
            Assert.Equal(100.00, adminVm.LedgerTotalDebt, precision: 2);
            Assert.Equal(1200.00, adminVm.LedgerTotalRepayments, precision: 2);
            Assert.Equal(4612.88, adminVm.LedgerOutstandingBalance, precision: 2);

            Assert.Equal(adminVm.DsmLedger.Count, ownerVm.PersonalLedger.Count);
            for (int i = 0; i < adminVm.DsmLedger.Count; i++)
            {
                Assert.Equal(adminVm.DsmLedger[i].Date.Date, ownerVm.PersonalLedger[i].Date.Date);
                Assert.Equal(adminVm.DsmLedger[i].Shift, ownerVm.PersonalLedger[i].Shift);
                Assert.Equal(adminVm.DsmLedger[i].Description, ownerVm.PersonalLedger[i].Description);
                Assert.Equal(adminVm.DsmLedger[i].Remarks, ownerVm.PersonalLedger[i].Remarks);
                Assert.Equal(adminVm.DsmLedger[i].Debit, ownerVm.PersonalLedger[i].Debit, precision: 2);
                Assert.Equal(adminVm.DsmLedger[i].Credit, ownerVm.PersonalLedger[i].Credit, precision: 2);
                Assert.Equal(adminVm.DsmLedger[i].RunningBalance, ownerVm.PersonalLedger[i].RunningBalance, precision: 2);
            }

            // Check All History command alignment
            await adminVm.SetAllHistoryRangeAsync();
            await ownerVm.SetPersonalAllHistoryRangeAsync();

            Assert.Equal(adminVm.LedgerStartDate, ownerVm.PersonalLedgerStartDate);
            Assert.Equal(adminVm.LedgerEndDate, ownerVm.PersonalLedgerEndDate);
            Assert.Equal(adminVm.LedgerOpeningBalance, ownerVm.PersonalLedgerOpeningBalance, precision: 2);
            Assert.Equal(adminVm.LedgerTotalDebt, ownerVm.PersonalLedgerTotalDebt, precision: 2);
            Assert.Equal(adminVm.LedgerTotalRepayments, ownerVm.PersonalLedgerTotalRepayments, precision: 2);
            Assert.Equal(adminVm.LedgerOutstandingBalance, ownerVm.PersonalLedgerOutstandingBalance, precision: 2);
        }
        finally
        {
            typeof(App).GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, previousServices);
        }
    }

    [Fact]
    public async Task Scenario16_DisposableCloneDatabase_RealClientVerification()
    {
        var localAppDb = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FuelPro",
            "fuelPro.db");

        if (!File.Exists(localAppDb))
        {
            // CI / clean build environment without local snapshot: verified via Scenarios 01-15 & 17-20.
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"fuelpro_clone_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tempClonePath = Path.Combine(tempDir, "fuelPro.db");
        File.Copy(localAppDb, tempClonePath, overwrite: true);

        try
        {
            var rwOptions = new DbContextOptionsBuilder<FuelProDbContext>()
                .UseSqlite($"Data Source={tempClonePath}")
                .Options;

            using var cloneDb = new FuelProDbContext(rwOptions);
            var reconciler = new DsmPersonalDebtorReconciler(cloneDb, new DsmCalculationService());

            // 1. Pre-reconcile scan catches Rahul PD=363 (₹8,993.995), PD=346 (₹281.82), Nirjala PD=46 (₹1,597.99), duplicates, and EID=653
            var preScan = await reconciler.ScanAsync();
            Assert.True(preScan.Success, preScan.Error);
            Assert.NotNull(preScan.Data);
            Assert.Contains(preScan.Data!.Items, i => i.DsmEntryId == 673 && i.AnomalyKind == DsmShortageAnomalyKind.StaleShortageAmountMismatch);
            Assert.Contains(preScan.Data.Items, i => i.DsmEntryId == 662 && i.AnomalyKind == DsmShortageAnomalyKind.StaleExcessOrBalancedShortageRow);
            Assert.Contains(preScan.Data.Items, i => i.DsmEntryId == 93 && i.AnomalyKind == DsmShortageAnomalyKind.StaleExcessOrBalancedShortageRow);
            Assert.Contains(preScan.Data.Items, i => i.DsmEntryId == 305 && i.AnomalyKind == DsmShortageAnomalyKind.DuplicateAutoShortageRows);
            Assert.Contains(preScan.Data.Items, i => i.DsmEntryId == 536 && i.AnomalyKind == DsmShortageAnomalyKind.DuplicateAutoShortageRows);
            Assert.Contains(preScan.Data.Items, i => i.DsmEntryId == 561 && i.AnomalyKind == DsmShortageAnomalyKind.DuplicateAutoShortageRows);
            Assert.Contains(preScan.Data.Items, i => i.DsmEntryId == 565 && i.AnomalyKind == DsmShortageAnomalyKind.DuplicateAutoShortageRows);
            Assert.Contains(preScan.Data.Items, i => i.DsmEntryId == 653 && i.AnomalyKind == DsmShortageAnomalyKind.MissingAutoShortageRow);

            // 2. Startup RecalculationMigrationService automatically runs the one-time repair on existing client DBs
            var migrationSvc = new RecalculationMigrationService(cloneDb, new DsmCalculationService());
            await migrationSvc.RunIfNeededAsync();

            var metaDone = await cloneDb.AppMeta.AsNoTracking().FirstOrDefaultAsync(m => m.Key == "DsmAutoShortageReconcileV1Done");
            Assert.Equal("true", metaDone?.Value);

            // Running a second time is strictly idempotent and finds zero remaining safe auto-fixes
            await migrationSvc.RunIfNeededAsync();
            var postScan = await reconciler.ScanAsync();
            Assert.True(postScan.Success, postScan.Error);
            Assert.Equal(0, postScan.Data!.SafeAutoCount);

            // 3. Verify Rahul Shingvi stale ₹8,993.995 (EID=673) & ₹281.82 (EID=662) are fixed cleanly
            var pd363 = await cloneDb.DsmPersonalDebtors.AsNoTracking().SingleAsync(p => p.Id == 363);
            Assert.True(Math.Abs(pd363.Amount - 0.255) < 0.01, $"Expected PD=363 ~0.255, got {pd363.Amount}");
            var eid673 = await cloneDb.DsmEntries.AsNoTracking().SingleAsync(e => e.DsmEntryId == 673);
            Assert.True(Math.Abs((double)eid673.Mismatch - (-0.255)) < 0.01, $"Expected EID=673 Mismatch ~-0.255, got {eid673.Mismatch}");
            Assert.False(await cloneDb.DsmPersonalDebtors.AsNoTracking().AnyAsync(p => p.Id == 346));
            Assert.False(await cloneDb.DsmPersonalDebtors.AsNoTracking().AnyAsync(p => p.Id == 46));
            Assert.True(await cloneDb.SyncTombstones.AsNoTracking().AnyAsync(t => t.TableName == "DsmPersonalDebtors" && t.LocalRecordId == 346));
            Assert.True(await cloneDb.SyncTombstones.AsNoTracking().AnyAsync(t => t.TableName == "DsmPersonalDebtors" && t.LocalRecordId == 46));

            // Duplicate groups deduplicated to 1 survivor each
            Assert.Equal(1, await cloneDb.DsmPersonalDebtors.AsNoTracking().CountAsync(p => p.DsmEntryId == 305));
            Assert.Equal(1, await cloneDb.DsmPersonalDebtors.AsNoTracking().CountAsync(p => p.DsmEntryId == 536));
            Assert.Equal(1, await cloneDb.DsmPersonalDebtors.AsNoTracking().CountAsync(p => p.DsmEntryId == 561));
            Assert.Equal(1, await cloneDb.DsmPersonalDebtors.AsNoTracking().CountAsync(p => p.DsmEntryId == 565));

            // Missing EID=653 (-2.77) backfilled while repayment-linked PD=299 remains untouched
            Assert.Equal(1, await cloneDb.DsmPersonalDebtors.AsNoTracking().CountAsync(p => p.DsmEntryId == 653));
            Assert.Equal(1, await cloneDb.DsmPersonalDebtorRepayments.AsNoTracking().CountAsync(r => r.DsmPersonalDebtorId == 299));

            // 4. Verify Rahul Shingvi Nov 1 - Dec 17 ledger no longer has ₹8k-₹10k phantom debt
            var rahulNovDec = await DsmPersonalLedgerHelper.BuildLedgerAsync(cloneDb, "RAHUL SHINGVI", new DateTime(2026, 11, 1), new DateTime(2026, 12, 17));
            Assert.True(rahulNovDec.TotalBorrowed < 1000.0, $"Expected < 1000, got {rahulNovDec.TotalBorrowed}");
            Assert.Equal(rahulNovDec.ClosingOutstanding, rahulNovDec.OpeningBalance + rahulNovDec.TotalBorrowed - rahulNovDec.TotalRepaid, precision: 4);
            Assert.Equal(rahulNovDec.ClosingOutstanding, rahulNovDec.Rows.Last().RunningBalance, precision: 4);

            // 5. Verify Nirjala Gavade Nov 1 - Dec 17 includes excess (+0.61) offsets & clean Opening Balance (PD=46 removed)
            var nirjalaNovDec = await DsmPersonalLedgerHelper.BuildLedgerAsync(cloneDb, "NIRJALA GAVADE", new DateTime(2026, 11, 1), new DateTime(2026, 12, 17));
            Assert.True(nirjalaNovDec.OpeningBalance < 200.0, $"Expected Opening Balance without PD=46 (<200), got {nirjalaNovDec.OpeningBalance}");
            Assert.Contains(nirjalaNovDec.Rows, r => r.TransactionType == "Excess" && r.Date.Date == new DateTime(2026, 12, 2) && Math.Abs(r.Credit - 0.61) < 0.02);
            Assert.Contains(nirjalaNovDec.Rows, r => r.TransactionType == "Excess" && r.Date.Date == new DateTime(2026, 12, 5) && Math.Abs(r.Credit - 0.61) < 0.02);
            Assert.Equal(nirjalaNovDec.ClosingOutstanding, nirjalaNovDec.OpeningBalance + nirjalaNovDec.TotalBorrowed - nirjalaNovDec.TotalRepaid, precision: 4);

            // 6. Verify Balasaheb Vairale repayment remarks still use genuine source & summary == All History parity for all DSMs
            var summaries = await DsmPersonalLedgerHelper.LoadSummariesAsync(cloneDb);
            foreach (var s in summaries)
            {
                var (start, end) = await DsmPersonalLedgerHelper.GetAllHistoryRangeAsync(cloneDb, s.DsmName);
                var ledger = await DsmPersonalLedgerHelper.BuildLedgerAsync(cloneDb, s.DsmName, start, end);
                Assert.Equal(s.TotalBorrowed, ledger.TotalBorrowed, precision: 2);
                Assert.Equal(s.TotalRepaid, ledger.TotalRepaid, precision: 2);
                Assert.Equal(s.Balance, ledger.ClosingOutstanding, precision: 2);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Scenario17_PositiveExcessAndSubRupeeShortages_AppearInAdminAndOwnerLedgers()
    {
        var previousServices = typeof(App).GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
        try
        {
            using var context = CreateContext();
            var dsmName = "NIRJALA GAVADE";
            context.DsmUsers.Add(new DsmUser { FullName = dsmName, EmployeeCode = "EMP17", MobileNumber = "9000000017" });

            var octShift = await CreateShiftAsync(context, new DateTime(2026, 10, 25), "A");
            var dec2Shift = await CreateShiftAsync(context, new DateTime(2026, 12, 2), "A");
            var dec5Shift = await CreateShiftAsync(context, new DateTime(2026, 12, 5), "A");
            var dec8Shift = await CreateShiftAsync(context, new DateTime(2026, 12, 8), "A");

            // Oct excess +1.00 before Dec range (reduces Opening Balance by 1.00)
            await CreateDsmEntryAsync(context, octShift, dsmName, pumpId: 5, mismatch: 1.00m);
            await CreateDsmEntryAsync(context, dec2Shift, dsmName, pumpId: 5, mismatch: 0.61m);
            await CreateDsmEntryAsync(context, dec5Shift, dsmName, pumpId: 5, mismatch: 0.60m);
            var shortEntry = await CreateDsmEntryAsync(context, dec8Shift, dsmName, pumpId: 5, mismatch: -0.30m);

            context.DsmPersonalDebtors.AddRange(
                new DsmPersonalDebtor { DsmName = dsmName, Date = new DateTime(2026, 10, 20), Amount = 10.00, EntryType = "Operational", Remarks = "Auto Shift Shortage (Pump 5, Shift A)" },
                new DsmPersonalDebtor { DsmEntryId = shortEntry.DsmEntryId, DsmName = " nirjala gavade ", Date = new DateTime(2026, 12, 8), Amount = 0.30, EntryType = "Operational", Remarks = "Auto Shift Shortage (Pump 5, Shift A)" });
            await context.SaveChangesAsync();

            var sp = BuildViewModelServiceProvider(previousServices);
            using var adminVm = sp.GetRequiredService<DsmPersonalDebtorViewModel>();
            var ownerVm = sp.GetRequiredService<DsmPerformanceViewModel>();

            for (int w = 0; w < 30 && (adminVm.IsLoading || ownerVm.IsLoading); w++)
                await Task.Delay(50);

            await adminVm.LoadDataAsync();
            await ownerVm.LoadPersonalSummariesAsync();

            adminVm.SelectedSummary = adminVm.DsmSummaries.Single(s => s.DsmName == dsmName);
            ownerVm.SelectedPersonalSummary = ownerVm.PersonalDsmSummaries.Single(s => s.DsmName == dsmName);

            adminVm.LedgerStartDate = new DateTime(2026, 12, 1);
            adminVm.LedgerEndDate = new DateTime(2026, 12, 17);
            ownerVm.PersonalLedgerStartDate = new DateTime(2026, 12, 1);
            ownerVm.PersonalLedgerEndDate = new DateTime(2026, 12, 17);

            await adminVm.LoadLedgerAsync();
            await ownerVm.LoadPersonalLedgerAsync();

            // Prior: 10.00 shortage - 1.00 Oct excess = 9.00 Opening; Period: +0.30 borrowed, -(0.61+0.60) excess = -1.21; Closing = 8.09
            Assert.Equal(9.00, adminVm.LedgerOpeningBalance, precision: 2);
            Assert.Equal(0.30, adminVm.LedgerTotalDebt, precision: 2);
            Assert.Equal(1.21, adminVm.LedgerTotalRepayments, precision: 2);
            Assert.Equal(8.09, adminVm.LedgerOutstandingBalance, precision: 2);

            Assert.Equal(adminVm.LedgerOpeningBalance, ownerVm.PersonalLedgerOpeningBalance, precision: 2);
            Assert.Equal(adminVm.LedgerTotalDebt, ownerVm.PersonalLedgerTotalDebt, precision: 2);
            Assert.Equal(adminVm.LedgerTotalRepayments, ownerVm.PersonalLedgerTotalRepayments, precision: 2);
            Assert.Equal(adminVm.LedgerOutstandingBalance, ownerVm.PersonalLedgerOutstandingBalance, precision: 2);

            // Check All History matches Summary balance 8.09
            await adminVm.SetAllHistoryRangeAsync();
            Assert.Equal(8.09, adminVm.SelectedSummary!.Balance, precision: 2);
            Assert.Equal(8.09, adminVm.LedgerOutstandingBalance, precision: 2);
        }
        finally
        {
            typeof(App).GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, previousServices);
        }
    }

    [Fact]
    public async Task Scenario18_AutoShortageReconciler_RemovesStaleAndDuplicatesWithTombstones_AndProtectsRepayments()
    {
        using var context = CreateContext();
        context.AppMeta.AddRange(
            new AppMeta { Key = "Sync.StationId", Value = "STN-TEST" },
            new AppMeta { Key = "Sync.MachineId", Value = "MCH-TEST" });

        var shift = await CreateShiftAsync(context, new DateTime(2026, 11, 28), "A");

        // Case 1: Excess shift with stale shortage row (like EID=93)
        var excessEntry = new DsmEntry
        {
            ShiftId = shift.ShiftId,
            PumpId = 6,
            DsmName = "NIRJALA GAVADE",
            GrossSales = 1000m,
            TotalCollection = 1002.50m,
            Mismatch = 2.50m
        };

        // Case 2: Inflated stale shortage whose child collections yield -0.25m (like EID=673)
        var staleInflatedEntry = new DsmEntry
        {
            ShiftId = shift.ShiftId,
            PumpId = 1,
            DsmName = "RAHUL SHINGVI",
            GrossSales = 69969.85m,
            TotalCollection = 66092.60m,
            Mismatch = -3877.25m
        };

        // Case 3: Duplicate shortage rows
        var dupEntry = new DsmEntry
        {
            ShiftId = shift.ShiftId,
            PumpId = 5,
            DsmName = "RUGVED BHISE",
            GrossSales = 500m,
            TotalCollection = 495m,
            Mismatch = -5.00m
        };

        // Case 4: Balanced shift with child repayment attached -> must be blocked and preserved
        var protectedEntry = new DsmEntry
        {
            ShiftId = shift.ShiftId,
            PumpId = 3,
            DsmName = "BALASAHEB VAIRALE",
            GrossSales = 500m,
            TotalCollection = 501m,
            Mismatch = 1.00m
        };

        context.DsmEntries.AddRange(excessEntry, staleInflatedEntry, dupEntry, protectedEntry);
        await context.SaveChangesAsync();

        context.NozzleReadings.Add(new NozzleReading { DsmEntryId = staleInflatedEntry.DsmEntryId, NozzleNumber = 1, OpeningReading = 0, ClosingReading = 100, SaleLitres = 100, Rate = 699.6985, Amount = 69969.85 });
        context.CashDenominations.AddRange(
            new CashDenomination { DsmEntryId = staleInflatedEntry.DsmEntryId, CashType = "Cash1", TotalAmount = 61000 },
            new CashDenomination { DsmEntryId = staleInflatedEntry.DsmEntryId, CashType = "Cash3", TotalAmount = 8969.60 });

        var staleExcessPd = new DsmPersonalDebtor { DsmEntryId = excessEntry.DsmEntryId, DsmName = "NIRJALA GAVADE", Date = shift.ShiftDate, Amount = 1597.99, Remarks = "Auto Shift Shortage (Pump 6, Shift A)" };
        var staleInflatedPd = new DsmPersonalDebtor { DsmEntryId = staleInflatedEntry.DsmEntryId, DsmName = "RAHUL SHINGVI", Date = shift.ShiftDate, Amount = 8993.99, Remarks = "Auto Shift Shortage (Pump 1, Shift A)" };
        var dupPd1 = new DsmPersonalDebtor { DsmEntryId = dupEntry.DsmEntryId, DsmName = "RUGVED BHISE", Date = shift.ShiftDate, Amount = 5.00, Remarks = "Auto Shift Shortage (Pump 5, Shift A)" };
        var dupPd2 = new DsmPersonalDebtor { DsmEntryId = dupEntry.DsmEntryId, DsmName = "RUGVED BHISE", Date = shift.ShiftDate, Amount = 5.00, Remarks = "Auto Shift Shortage (Pump 5, Shift A)" };
        var protectedPd = new DsmPersonalDebtor { DsmEntryId = protectedEntry.DsmEntryId, DsmName = "BALASAHEB VAIRALE", Date = shift.ShiftDate, Amount = 100.00, Remarks = "Auto Shift Shortage (Pump 3, Shift A)" };

        context.DsmPersonalDebtors.AddRange(staleExcessPd, staleInflatedPd, dupPd1, dupPd2, protectedPd);
        await context.SaveChangesAsync();

        context.DsmPersonalDebtorRepayments.Add(new DsmPersonalDebtorRepayment
        {
            DsmPersonalDebtorId = protectedPd.Id,
            Date = new DateTime(2026, 11, 29),
            Amount = 50.00,
            PaymentMethod = "Cash",
            Source = "OwnerPayroll"
        });
        await context.SaveChangesAsync();

        var reconciler = new DsmPersonalDebtorReconciler(context, new DsmCalculationService());
        var scan = await reconciler.ScanAsync();
        Assert.True(scan.Success, scan.Error);
        Assert.Equal(3, scan.Data!.SafeAutoCount);
        Assert.Equal(1, scan.Data.ManualReviewCount);

        var apply = await reconciler.ApplyAsync(createBackup: false);
        Assert.True(apply.Success, apply.Error);
        Assert.Equal(1, apply.Data!.HeadersUpdatedCount);
        Assert.Equal(1, apply.Data.RowsUpdatedCount);
        Assert.Equal(2, apply.Data.RowsDeletedCount);
        Assert.Equal(1, apply.Data.DuplicateRowsRemovedCount);

        Assert.False(await context.DsmPersonalDebtors.AnyAsync(p => p.Id == staleExcessPd.Id));
        Assert.Equal(0.25, (await context.DsmPersonalDebtors.SingleAsync(p => p.Id == staleInflatedPd.Id)).Amount, precision: 2);
        Assert.Equal(1, await context.DsmPersonalDebtors.CountAsync(p => p.DsmEntryId == dupEntry.DsmEntryId));
        Assert.True(await context.DsmPersonalDebtors.AnyAsync(p => p.Id == protectedPd.Id));
        Assert.True(await context.DsmPersonalDebtorRepayments.AnyAsync(r => r.DsmPersonalDebtorId == protectedPd.Id));

        // Tombstones emitted for removed PDs so Supabase sync won't resurrect them
        Assert.True(await context.SyncTombstones.AnyAsync(t => t.TableName == "DsmPersonalDebtors" && t.RecordGuid == staleExcessPd.SyncGuid));
        Assert.True(await context.SyncTombstones.AnyAsync(t => t.TableName == "DsmPersonalDebtors" && t.RecordGuid == dupPd2.SyncGuid));
    }

    [Fact]
    public async Task Scenario19_DsmHistoricalIntegrityService_HeaderRepair_SynchronizesAutoShortage()
    {
        var previousServices = typeof(App).GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
        try
        {
            using var context = CreateContext();
            context.AppMeta.AddRange(
                new AppMeta { Key = "Sync.StationId", Value = "STN-INT" },
                new AppMeta { Key = "Sync.MachineId", Value = "MCH-INT" });

            var shift = await CreateShiftAsync(context, new DateTime(2026, 10, 24), "A");
            var entry = new DsmEntry
            {
                ShiftId = shift.ShiftId,
                PumpId = 6,
                DsmName = "NIRJALA GAVADE",
                GrossSales = 0m,
                TotalCollection = 1002.00m,
                Mismatch = -1000.00m
            };
            context.DsmEntries.Add(entry);
            await context.SaveChangesAsync();

            context.PumpMappings.AddRange(
                new PumpMapping { PumpId = 6, NozzleNumber = 1, IsActive = true },
                new PumpMapping { PumpId = 6, NozzleNumber = 2, IsActive = true });
            context.NozzleReadings.AddRange(
                new NozzleReading { DsmEntryId = entry.DsmEntryId, NozzleNumber = 1, OpeningReading = 0, ClosingReading = 5, SaleLitres = 5, Rate = 100, Amount = 500 },
                new NozzleReading { DsmEntryId = entry.DsmEntryId, NozzleNumber = 2, OpeningReading = 0, ClosingReading = 5, SaleLitres = 5, Rate = 100, Amount = 500 });
            context.CashDenominations.Add(new CashDenomination { DsmEntryId = entry.DsmEntryId, CashType = "Cash1", TotalAmount = 1002 });
            var stalePd = new DsmPersonalDebtor
            {
                DsmEntryId = entry.DsmEntryId,
                DsmName = "NIRJALA GAVADE",
                Date = shift.ShiftDate,
                Amount = 1000.00,
                Remarks = "Auto Shift Shortage (Pump 6, Shift A)"
            };
            context.DsmPersonalDebtors.Add(stalePd);
            await context.SaveChangesAsync();

            var sp = BuildViewModelServiceProvider(previousServices);
            var integritySvc = new DsmHistoricalIntegrityService(sp, new DsmCalculationService());
            var scanRes = await integritySvc.ScanHistoricalEntriesAsync();
            Assert.True(scanRes.Success, scanRes.Error);
            var zeroGrossFinding = Assert.Single(scanRes.Data!.Findings, f => f.Category == HistoricalIntegrityCategory.ZeroGrossSalesHeaderWithChildReadings);
            Assert.True(zeroGrossFinding.IsSafeForAutoRepair);

            var repairRes = await integritySvc.ApplyRepairsAsync(new[] { zeroGrossFinding }, dryRun: false);
            Assert.True(repairRes.Success, repairRes.Error);
            Assert.Equal(1, repairRes.Data!.AppliedCount);

            using var verifyDb = CreateContext();
            var updatedEntry = await verifyDb.DsmEntries.SingleAsync(e => e.DsmEntryId == entry.DsmEntryId);
            Assert.Equal(1000m, updatedEntry.GrossSales);
            Assert.Equal(2.00m, updatedEntry.Mismatch);
            Assert.False(await verifyDb.DsmPersonalDebtors.AnyAsync(p => p.Id == stalePd.Id));
            Assert.True(await verifyDb.SyncTombstones.AnyAsync(t => t.TableName == "DsmPersonalDebtors" && t.RecordGuid == stalePd.SyncGuid));
        }
        finally
        {
            typeof(App).GetProperty("Services", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, previousServices);
        }
    }

    [Fact]
    public async Task Scenario20_OwnerCalculationService_IncludesCash3AndItemizedPaymentFallback()
    {
        using var context = CreateContext();
        var shift = await CreateShiftAsync(context, new DateTime(2026, 12, 1), "A");
        var entry = new DsmEntry
        {
            ShiftId = shift.ShiftId,
            PumpId = 1,
            DsmName = "RAHUL SHINGVI",
            Shift = shift,
            NozzleReadings = new List<NozzleReading> { new() { Amount = 15000 } },
            CashDenominations = new List<CashDenomination>
            {
                new() { CashType = "Cash1", TotalAmount = 5000 },
                new() { CashType = "Cash3", TotalAmount = 2500 }
            },
            PaymentCollection = new PaymentCollection
            {
                Items = new List<PaymentCollectionItem>
                {
                    new() { CollectionTypeCode = "PHONEPE", Amount = 4500 },
                    new() { CollectionTypeCode = "PETROCARD", Amount = 3000 }
                }
            }
        };

        var ownerCalc = new OwnerCalculationService();
        var res = ownerCalc.Calculate(new[] { entry }, Array.Empty<Expense>(), Array.Empty<ShiftOtherCash>());

        Assert.Equal(5000, res.CashDeposit, precision: 2);
        Assert.Equal(2500, res.CashInHand, precision: 2);
        Assert.Equal(4500, res.PhonePeDirect, precision: 2);
        Assert.Equal(3000, res.PetroCard, precision: 2);
        Assert.Equal(0, res.Mismatch, precision: 2);
    }
}
