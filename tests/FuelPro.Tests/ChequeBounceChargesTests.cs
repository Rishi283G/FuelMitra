using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Data.Services;
using FuelPro.UI;
using FuelPro.UI.Printing;
using FuelPro.UI.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class ChequeBounceChargesTests
{
    [Fact]
    public void ManagerCanAddChequeBounceCharge_UpdatesDirectoryLedgerAndCarryForward()
    {
        RunInStaWithInMemoryDb(async sp =>
        {
            var auth = sp.GetRequiredService<AuthService>();
            var login = await auth.LoginAsync("manager1", "1111");
            Assert.True(login.Success, login.Error);

            using var vm = sp.GetRequiredService<DebtorManagementViewModel>();
            Assert.True(vm.IsManagerOnly);
            Assert.False(vm.IsOwner);

            await vm.LoadDataAsync();

            vm.BounceDebtorName = "MITALI LOGISTICS";
            vm.BounceChequeNumber = "CHQ-5502";
            vm.BounceChargeAmount = 650.0;
            vm.BounceChargeDate = new DateTime(2026, 12, 5);
            vm.BounceRemarks = "Bank return fee";

            await vm.AddChequeBounceChargeCommand.ExecuteAsync(null);

            Assert.Contains("added successfully", vm.BounceStatusMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, vm.BounceChargeAmount);
            Assert.Equal(string.Empty, vm.BounceChequeNumber);
            Assert.Equal(string.Empty, vm.BounceRemarks);

            var row = Assert.Single(vm.Debtors, d => d.Name == "MITALI LOGISTICS");
            Assert.Equal(5650.0, row.TotalDebt);
            Assert.Equal(5650.0, row.OutstandingBalance);

            // Nov statement must NOT include the Dec 5 bounce charge even though anchored to Nov 30 DsmEntry
            vm.LedgerDebtorName = "MITALI LOGISTICS";
            vm.LedgerStartDate = new DateTime(2026, 11, 1);
            vm.LedgerEndDate = new DateTime(2026, 11, 30);
            await vm.LoadLedgerAsync();
            Assert.Equal(5000.0, vm.LedgerTotalDebt);
            Assert.Equal(5000.0, vm.LedgerOutstandingBalance);

            // Dec statement must carry forward 5000.00 and show Cheque Bounce Charges clearly
            vm.LedgerStartDate = new DateTime(2026, 12, 1);
            vm.LedgerEndDate = new DateTime(2026, 12, 10);
            await vm.LoadLedgerAsync();
            Assert.Equal(5000.0, vm.LedgerOpeningBalance);
            Assert.Equal(650.0, vm.LedgerTotalDebt);
            Assert.Equal(5650.0, vm.LedgerOutstandingBalance);

            var bounceTx = Assert.Single(vm.LedgerTransactions, t => t.TransactionType == "Debt");
            Assert.Equal(new DateTime(2026, 12, 5), bounceTx.Date.Date);
            Assert.Equal("—", bounceTx.Shift);
            Assert.Equal("Cheque Bounce Charges (Cheque No: CHQ-5502, Bank return fee)", bounceTx.Description);
            Assert.Equal(650.0, bounceTx.Debit);
            Assert.Equal(0.0, bounceTx.Credit);
        });
    }

    [Fact]
    public void OwnerCannotSeeOrAddChequeBounceCharge()
    {
        RunInStaWithInMemoryDb(async sp =>
        {
            var auth = sp.GetRequiredService<AuthService>();
            var login = await auth.LoginAsync("owner1", "9999");
            Assert.True(login.Success, login.Error);

            using var vm = sp.GetRequiredService<DebtorManagementViewModel>();
            Assert.True(vm.IsOwner);
            Assert.False(vm.IsManagerOnly);

            vm.BounceDebtorName = "MITALI LOGISTICS";
            vm.BounceChargeAmount = 650.0;
            await vm.AddChequeBounceChargeCommand.ExecuteAsync(null);

            Assert.Contains("Only managers", vm.BounceStatusMessage, StringComparison.OrdinalIgnoreCase);

            using var verifyDb = sp.GetRequiredService<FuelProDbContext>();
            var savedBounceCount = await verifyDb.DebitEntries
                .CountAsync(d => d.PaymentMethod == DebitEntry.ChequeBouncePaymentMethod);
            Assert.Equal(0, savedBounceCount);
        });
    }

    [Fact]
    public void ChildCollectionReconcilerAndDsmCalculations_PreserveAndExcludeChequeBounceCharges()
    {
        RunInStaWithInMemoryDb(async sp =>
        {
            var auth = sp.GetRequiredService<AuthService>();
            await auth.LoginAsync("manager1", "1111");

            using var vm = sp.GetRequiredService<DebtorManagementViewModel>();
            vm.BounceDebtorName = "MITALI LOGISTICS";
            vm.BounceChequeNumber = "CHQ-7710";
            vm.BounceChargeAmount = 450.0;
            vm.BounceChargeDate = new DateTime(2026, 12, 6);
            await vm.AddChequeBounceChargeCommand.ExecuteAsync(null);

            using var verifyDb = sp.GetRequiredService<FuelProDbContext>();
            var anchor = await verifyDb.DsmEntries
                .Include(e => e.Shift)
                .Include(e => e.DebitEntries)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                .Include(e => e.Expenses)
                .Include(e => e.TestingEntries)
                .Include(e => e.CashDenominations)
                .Include(e => e.QrPayments)
                .Include(e => e.KhandharePetroleumEntries)
                .FirstAsync();

            // Reconciling credit slips on anchor DsmEntry must preserve ChequeBounce rows
            await ChildCollectionReconciler.ReconcileDebitEntriesAsync(
                verifyDb,
                anchor.DsmEntryId,
                new[]
                {
                    new DebitEntry
                    {
                        DebtorName = "MITALI LOGISTICS",
                        Amount = 5000.0,
                        SlipNumber = "101",
                        PaymentMethod = "Credit"
                    }
                });
            await verifyDb.SaveChangesAsync();

            var afterReconcile = await verifyDb.DebitEntries
                .AsNoTracking()
                .Where(d => d.DsmEntryId == anchor.DsmEntryId)
                .ToListAsync();
            Assert.Equal(2, afterReconcile.Count);
            Assert.Contains(afterReconcile, d => d.PaymentMethod == DebitEntry.ChequeBouncePaymentMethod && Math.Abs(d.Amount - 450.0) < 0.01);

            // Dynamic DSM calculation & shift aggregation must exclude ChequeBounce charges
            var calcInputs = DsmEntryCalculationBuilder.FromEntryGroup(
                new[] { anchor },
                debitsFallback: afterReconcile);
            Assert.Single(calcInputs.DebitEntries);
            Assert.Equal(5000m, calcInputs.DebitEntries[0].Amount);

            var agg = new ShiftAggregationService();
            var reloadedWithDebits = await verifyDb.DsmEntries
                .AsNoTracking()
                .Include(e => e.Shift)
                .Include(e => e.DebitEntries)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                .Include(e => e.Expenses)
                .Include(e => e.TestingEntries)
                .Include(e => e.CashDenominations)
                .ToListAsync();
            var dsmSummary = agg.BuildDsmSummaryRows(reloadedWithDebits);
            var creditorRows = agg.BuildCreditorRows(reloadedWithDebits);
            Assert.Single(dsmSummary);
            Assert.Equal(5000.0, dsmSummary[0].Debit);
            Assert.Single(creditorRows);
            Assert.Equal(5000.0, creditorRows[0].Amount);

            var dayReport = new DayReportDto();
            var mdes = DayTotalMdesReportBuilder.Build(
                dayReport,
                new DateTime(2026, 11, 30),
                new DateTime(2026, 11, 30),
                reloadedWithDebits,
                Array.Empty<PumpMapping>(),
                Array.Empty<TankDefinition>(),
                Array.Empty<AgsShiftImport>(),
                Array.Empty<FuelTanker>(),
                Array.Empty<Expense>(),
                Array.Empty<CreditorRepayment>(),
                null);
            Assert.Single(mdes.CreditorDescriptions);
            Assert.Equal(5000.0, mdes.CreditorDescriptions[0].Amount);
        });
    }

    [Fact]
    public void DebtorManagementViewXaml_HasManagerOnlyChequeBounceCardNextToLogRepayment()
    {
        string xamlPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "FuelPro.UI", "Views", "DebtorManagementView.xaml"));
        Assert.True(File.Exists(xamlPath), $"View missing at {xamlPath}");

        string xaml = File.ReadAllText(xamlPath);
        int repaymentIdx = xaml.IndexOf("<!-- Panel B: Log Repayment -->", StringComparison.Ordinal);
        int bounceIdx = xaml.IndexOf("<!-- Panel B2: Cheque Bounce Charges (Manager Only) -->", StringComparison.Ordinal);
        int vehiclesIdx = xaml.IndexOf("<!-- Panel C: Manage Vehicles -->", StringComparison.Ordinal);

        Assert.True(repaymentIdx >= 0 && bounceIdx > repaymentIdx && vehiclesIdx > bounceIdx);
        string cardBlock = xaml.Substring(bounceIdx, vehiclesIdx - bounceIdx);
        Assert.Contains("Visibility=\"{Binding IsManagerOnly, Converter={StaticResource BoolToVis}}\"", cardBlock);
        Assert.Contains("Command=\"{Binding AddChequeBounceChargeCommand}\"", cardBlock);
        Assert.Contains("Cheque Bounce Charges", cardBlock);
    }

    private static void RunInStaWithInMemoryDb(Func<IServiceProvider, Task> testBody)
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        string dbName = "MitaliBounceTests_" + Guid.NewGuid().ToString("N");
        Exception? threadEx = null;

        var thread = new Thread(() =>
        {
            try
            {
                var services = new ServiceCollection();
                services.AddDbContext<FuelProDbContext>(
                    opt => opt.UseInMemoryDatabase(dbName),
                    ServiceLifetime.Transient);
                services.AddTransient<DbContext>(sp => sp.GetRequiredService<FuelProDbContext>());
                services.AddSingleton<ICreditorRepository, CreditorRepository>();
                services.AddSingleton<ICreditorRepaymentRepository, CreditorRepaymentRepository>();
                services.AddSingleton<IDsmEntryRepository, DsmEntryRepository>();
                services.AddSingleton<IDebtorVehicleRepository, DebtorVehicleRepository>();
                services.AddSingleton<IUserRepository, UserRepository>();
                services.AddScoped<IDayLockService, DayLockService>();
                services.AddScoped<IAuditLogService, AuditLogService>();
                services.AddSingleton<AuthService>();
                services.AddSingleton<PrintService>();
                services.AddSingleton<ExcelExportService>();
                services.AddSingleton<IShiftCycleService, ShiftCycleService>();
                services.AddTransient<DebtorManagementViewModel>();

                using var sp = services.BuildServiceProvider();
                var oldServices = App.Services;
                typeof(App).GetProperty("Services")?.SetValue(null, sp);
                try
                {
                    using (var db = sp.GetRequiredService<FuelProDbContext>())
                    {
                        db.Users.AddRange(
                            new User { Username = "manager1", PinHash = BCrypt.Net.BCrypt.HashPassword("1111"), Role = "Manager", IsActive = true },
                            new User { Username = "owner1", PinHash = BCrypt.Net.BCrypt.HashPassword("9999"), Role = "Owner", IsActive = true });

                        var shift = new Shift { ShiftDate = new DateTime(2026, 11, 30), ShiftType = "A", CreatedAt = new DateTime(2026, 11, 30, 18, 0, 0) };
                        db.Shifts.Add(shift);
                        db.SaveChanges();

                        var dsm = new DsmEntry
                        {
                            ShiftId = shift.ShiftId,
                            PumpId = 1,
                            DsmName = "DSM A",
                            GrossSales = 5000m,
                            TotalCreditors = 5000m,
                            TotalCollection = 5000m,
                            CreatedAt = new DateTime(2026, 11, 30, 18, 0, 0)
                        };
                        db.DsmEntries.Add(dsm);
                        db.SaveChanges();

                        db.NozzleReadings.Add(new NozzleReading { DsmEntryId = dsm.DsmEntryId, NozzleNumber = 1, FuelType = "HSD", OpeningReading = 100, ClosingReading = 150, Rate = 100, SaleLitres = 50, Amount = 5000 });
                        db.Creditors.Add(new Creditor { Name = "MITALI LOGISTICS", Phone = "9876543210", IsActive = true });
                        db.DebitEntries.Add(new DebitEntry
                        {
                            DsmEntryId = dsm.DsmEntryId,
                            DebtorName = "MITALI LOGISTICS",
                            Amount = 5000.0,
                            SlipNumber = "101",
                            PaymentMethod = "Credit",
                            CreatedAt = new DateTime(2026, 11, 30, 18, 0, 0)
                        });
                        db.SaveChanges();
                    }

                    testBody(sp).GetAwaiter().GetResult();
                }
                finally
                {
                    typeof(App).GetProperty("Services")?.SetValue(null, oldServices);
                }
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA test timed out");
        if (threadEx != null) throw new Exception("STA check failed", threadEx);
    }
}
