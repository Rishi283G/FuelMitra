using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.DTOs;
using FuelPro.UI.Printing;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Serilog;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Sync;
using Microsoft.EntityFrameworkCore;

namespace FuelPro.UI.ViewModels;

public class DebtorDisplayRow
{
    public int CreditorId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public double OpeningBalance { get; set; }
    public double TotalDebt { get; set; }
    public double TotalRepayment { get; set; }
    public double OutstandingBalance => OpeningBalance + TotalDebt - TotalRepayment;
}

public class LedgerTransactionRow
{
    public DateTime Date { get; set; }
    public string Shift { get; set; } = "—";
    public string Description { get; set; } = string.Empty;
    public double Debit { get; set; }
    public double Credit { get; set; }
    public double RunningBalance { get; set; }

    public string TransactionType { get; set; } = string.Empty; // "Debt" or "Repayment"
    public int TransactionId { get; set; }
    public string? SlipNumber { get; set; }
    public string? Remarks { get; set; }
    public string? VehicleNumber { get; set; }
    public double Amount { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool CanEdit { get; set; }
    public string? PaymentMode { get; set; }
}

public partial class DebtorManagementViewModel : ObservableObject, IDisposable
{
    private int _debtorRefreshPending;
    private int _debtorRefreshDispatchScheduled;
    private int _isDebtorRefreshRunning;
    private bool _suppressLedgerReloadOnNameChange;
    private bool _disposed;
    private readonly ICreditorRepository _creditorRepo;
    private readonly IServiceProvider _services;
    private readonly ICreditorRepaymentRepository _repaymentRepo;
    private readonly IDsmEntryRepository _dsmRepo;
    private readonly PrintService _printService;
    private readonly ExcelExportService _excelExportService;
    private readonly FuelProDbContext _dbContext;
    private readonly ICollectionTypeService? _collectionTypeService;
    private readonly IFeatureToggleService? _featureService;
    private readonly IShiftCycleService _shiftCycleService;
    private readonly Dictionary<string, bool> _paymentModeTidMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _logger = Log.ForContext<DebtorManagementViewModel>();

    [ObservableProperty] private bool _isLoading;

    // Debtors directory
    [ObservableProperty] private ObservableCollection<DebtorDisplayRow> _debtors = new();
    [ObservableProperty] private ObservableCollection<Creditor> _debtorsList = new();

    // Debtor edit / create form
    [ObservableProperty] private string _newDebtorName = "";
    [ObservableProperty] private string _newDebtorPhone = "";
    [ObservableProperty] private bool _isEditingDebtor;
    [ObservableProperty] private int? _editingDebtorId;
    [ObservableProperty] private string _debtorStatusMessage = "";
    [ObservableProperty] private string _debtorFormTitle = "Add New Debtor";
    [ObservableProperty] private string _debtorButtonContent = "Save Debtor";

    // Repayment logging form
    [ObservableProperty] private string _selectedDebtorName = "";
    [ObservableProperty] private double _selectedDebtorOutstandingBalance;
    [ObservableProperty] private double _selectedDebtorTotalDebt;
    [ObservableProperty] private double _selectedDebtorTotalRepaid;

    partial void OnSelectedDebtorNameChanged(string value)
    {
        UpdateSelectedDebtorInfo();
    }

    public void UpdateSelectedDebtorInfo()
    {
        if (string.IsNullOrWhiteSpace(SelectedDebtorName))
        {
            SelectedDebtorOutstandingBalance = 0;
            SelectedDebtorTotalDebt = 0;
            SelectedDebtorTotalRepaid = 0;
            return;
        }

        var row = Debtors.FirstOrDefault(d => d.Name.Trim().Equals(SelectedDebtorName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (row != null)
        {
            SelectedDebtorTotalDebt = row.TotalDebt;
            SelectedDebtorTotalRepaid = row.TotalRepayment;
            SelectedDebtorOutstandingBalance = row.OutstandingBalance;
        }
        else
        {
            SelectedDebtorTotalDebt = 0;
            SelectedDebtorTotalRepaid = 0;
            SelectedDebtorOutstandingBalance = 0;
        }
    }

    [ObservableProperty] private double _repaymentAmount;
    [ObservableProperty] private string? _chequeNumber = "";
    [ObservableProperty] private DateTime _repaymentDate = DateTime.Today;
    [ObservableProperty] private string _selectedPaymentMode = "Cash";
    [ObservableProperty] private string _repaymentStatus = "";
    [ObservableProperty] private string? _cardTid = "";
    [ObservableProperty] private string? _cardBatch = "";
    [ObservableProperty] private bool _isTidBatchRequired;
    [ObservableProperty] private int? _denom500;
    [ObservableProperty] private int? _denom200;
    [ObservableProperty] private int? _denom100;
    [ObservableProperty] private int? _denom50;
    [ObservableProperty] private int? _denom20;
    [ObservableProperty] private int? _denom10;
    [ObservableProperty] private int? _coins;
    public ObservableCollection<string> PaymentModes { get; } = new();
    [ObservableProperty] private string _selectedRepaymentShift = "Shift A";
    public ObservableCollection<string> RepaymentShifts { get; } = new();

    // Cheque bounce charge logging form (Manager only)
    [ObservableProperty] private string _bounceDebtorName = "";
    [ObservableProperty] private string? _bounceChequeNumber = "";
    [ObservableProperty] private double _bounceChargeAmount;
    [ObservableProperty] private DateTime _bounceChargeDate = DateTime.Today;
    [ObservableProperty] private string _bounceRemarks = "";
    [ObservableProperty] private string _bounceStatusMessage = "";

    // True when Cash is selected — used for XAML visibility of denomination grid vs manual amount
    public bool IsCashPaymentMode => SelectedPaymentMode == "Cash";

    partial void OnSelectedPaymentModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsCashPaymentMode));
        IsTidBatchRequired = _paymentModeTidMap.TryGetValue(value ?? "", out bool req) && req;
        if (!IsTidBatchRequired)
        {
            CardTid = "";
            CardBatch = "";
        }
        if (value == "Cash")
        {
            RecalculateCashAmount();
        }
        else
        {
            Denom500 = null; Denom200 = null; Denom100 = null;
            Denom50 = null; Denom20 = null; Denom10 = null; Coins = null;
        }
    }

    partial void OnDenom500Changed(int? value) { if (SelectedPaymentMode == "Cash") RecalculateCashAmount(); }
    partial void OnDenom200Changed(int? value) { if (SelectedPaymentMode == "Cash") RecalculateCashAmount(); }
    partial void OnDenom100Changed(int? value) { if (SelectedPaymentMode == "Cash") RecalculateCashAmount(); }
    partial void OnDenom50Changed(int? value)  { if (SelectedPaymentMode == "Cash") RecalculateCashAmount(); }
    partial void OnDenom20Changed(int? value)  { if (SelectedPaymentMode == "Cash") RecalculateCashAmount(); }
    partial void OnDenom10Changed(int? value)  { if (SelectedPaymentMode == "Cash") RecalculateCashAmount(); }
    partial void OnCoinsChanged(int? value)    { if (SelectedPaymentMode == "Cash") RecalculateCashAmount(); }

    private void RecalculateCashAmount()
    {
        double denomTotal = (Denom500 ?? 0) * 500
                          + (Denom200 ?? 0) * 200
                          + (Denom100 ?? 0) * 100
                          + (Denom50  ?? 0) * 50
                          + (Denom20  ?? 0) * 20
                          + (Denom10  ?? 0) * 10
                          + (Coins    ?? 0) * 1;
        if (denomTotal > 0)
        {
            RepaymentAmount = denomTotal;
        }
    }

    // Ledger statements
    [ObservableProperty] private string _ledgerDebtorName = "";
    [ObservableProperty] private double _selectedLedgerDebtorAllTimeDebt;
    [ObservableProperty] private double _selectedLedgerDebtorAllTimeRepaid;
    [ObservableProperty] private double _selectedLedgerDebtorAllTimeOutstanding;

    partial void OnLedgerDebtorNameChanged(string value)
    {
        if (_suppressLedgerReloadOnNameChange)
            return;

        if (!string.IsNullOrWhiteSpace(value))
        {
            var row = Debtors.FirstOrDefault(d => d.Name.Trim().Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
            if (row != null)
            {
                SelectedLedgerDebtorAllTimeDebt = row.TotalDebt;
                SelectedLedgerDebtorAllTimeRepaid = row.TotalRepayment;
                SelectedLedgerDebtorAllTimeOutstanding = row.OutstandingBalance;
            }
            _ = LoadLedgerAsync();
        }
        else
        {
            SelectedLedgerDebtorAllTimeDebt = 0;
            SelectedLedgerDebtorAllTimeRepaid = 0;
            SelectedLedgerDebtorAllTimeOutstanding = 0;
            LedgerTransactions.Clear();
            LedgerOpeningBalance = 0;
            LedgerTotalDebt = 0;
            LedgerTotalRepayments = 0;
            LedgerOutstandingBalance = 0;
        }
    }

    [ObservableProperty] private DateTime _ledgerStartDate = DateTime.Today.AddDays(-30);
    [ObservableProperty] private DateTime _ledgerEndDate = DateTime.Today;
    [ObservableProperty] private ObservableCollection<LedgerTransactionRow> _ledgerTransactions = new();
    [ObservableProperty] private double _ledgerOutstandingBalance;
    [ObservableProperty] private double _ledgerOpeningBalance;
    [ObservableProperty] private double _ledgerTotalDebt;
    [ObservableProperty] private double _ledgerTotalRepayments;
    [ObservableProperty] private string _ledgerStatus = "";

    // Transaction editing properties
    [ObservableProperty] private LedgerTransactionRow? _selectedTransaction;
    [ObservableProperty] private bool _isEditingTransaction;
    [ObservableProperty] private DateTime _editTxDate = DateTime.Today;
    [ObservableProperty] private double _editTxAmount;
    [ObservableProperty] private string? _editTxSlipNumber;
    [ObservableProperty] private string? _editTxVehicleNumber;
    [ObservableProperty] private string? _editTxRemarks;
    [ObservableProperty] private string _editReason = "";
    [ObservableProperty] private string _editTxStatusMessage = "";

    public bool IsDebtTransaction => SelectedTransaction?.TransactionType == "Debt";
    public string EditTxSlipNumberHint => SelectedTransaction?.TransactionType == "Repayment" ? "Ref / Cheque Number" : "Slip Number";

    partial void OnSelectedTransactionChanged(LedgerTransactionRow? value)
    {
        OnPropertyChanged(nameof(IsDebtTransaction));
        OnPropertyChanged(nameof(EditTxSlipNumberHint));
    }

    public bool IsOwner => App.Services.GetRequiredService<AuthService>().CurrentUser?.IsOwner ?? false;
    public bool IsManagerOnly => (_services ?? App.Services).GetService<AuthService>()?.CurrentUser is { } user && user.IsManager && !user.IsOwner;

    // Vehicle management properties
    [ObservableProperty] private DebtorDisplayRow? _selectedDebtor;
    [ObservableProperty] private ObservableCollection<DebtorVehicle> _selectedDebtorVehicles = new();
    [ObservableProperty] private string _newVehicleNumber = "";
    [ObservableProperty] private string _vehicleStatusMessage = "";
    [ObservableProperty] private bool _isDebtorSelected;

    // Debtor totals editing fields
    [ObservableProperty] private double _editTotalDebt;
    [ObservableProperty] private double _editRepaidAmount;
    [ObservableProperty] private DateTime _editDebtDate = DateTime.Today;
    [ObservableProperty] private DateTime _editRepaymentDate = DateTime.Today;
    [ObservableProperty] private string _editEntryDetails = "Profile Edit Adjustment";
    [ObservableProperty] private double _editingDebtorOpeningBalance;

    public double EditOutstandingBalance => EditingDebtorOpeningBalance + EditTotalDebt - EditRepaidAmount;

    partial void OnEditTotalDebtChanged(double value) => OnPropertyChanged(nameof(EditOutstandingBalance));
    partial void OnEditRepaidAmountChanged(double value) => OnPropertyChanged(nameof(EditOutstandingBalance));
    partial void OnEditingDebtorOpeningBalanceChanged(double value) => OnPropertyChanged(nameof(EditOutstandingBalance));

    // Vehicle edit form state
    [ObservableProperty] private int? _editingVehicleId;
    [ObservableProperty] private string _vehicleButtonContent = "Add";
    [ObservableProperty] private bool _isEditingVehicle;

    partial void OnEditingVehicleIdChanged(int? value) => IsEditingVehicle = value.HasValue;

    [ObservableProperty] private int _selectedTabIndex;

    [ObservableProperty] private Creditor? _selectedVehicleCreditor;

    partial void OnSelectedVehicleCreditorChanged(Creditor? value)
    {
        if (value == null)
        {
            SelectedDebtor = null;
        }
        else
        {
            SelectedDebtor = Debtors.FirstOrDefault(d => d.CreditorId == value.CreditorId);
        }
    }

    [ObservableProperty] private Creditor? _selectedDebtorForEdit;

    partial void OnSelectedDebtorForEditChanged(Creditor? value)
    {
        if (value == null)
        {
            CancelEditDebtor();
        }
        else
        {
            var row = Debtors.FirstOrDefault(d => d.CreditorId == value.CreditorId);
            if (row != null)
            {
                EditDebtor(row);
            }
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedDebtorAsync()
    {
        if (!EditingDebtorId.HasValue) return;
        var debtorName = NewDebtorName;
        var confirm = MessageBox.Show(
            $"Are you sure you want to delete debtor '{debtorName}'?\nThis will hide the debtor from new transactions.",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        
        if (confirm != MessageBoxResult.Yes) return;

        var result = await _creditorRepo.SoftDeleteAsync(EditingDebtorId.Value);
        if (result.Success)
        {
            DebtorStatusMessage = "✅ Debtor deleted successfully.";
            CancelEditDebtor();
            await LoadDataAsync();
        }
        else
        {
            DebtorStatusMessage = $"❌ {result.Error}";
        }
    }

    partial void OnSelectedDebtorChanged(DebtorDisplayRow? value)
    {
        IsDebtorSelected = value != null;
        _ = LoadSelectedDebtorVehiclesAsync();
    }

    public async Task LoadSelectedDebtorVehiclesAsync()
    {
        NewVehicleNumber = "";
        VehicleStatusMessage = "";
        SelectedDebtorVehicles.Clear();
        if (SelectedDebtor == null) return;

        var repo = App.Services.GetRequiredService<IDebtorVehicleRepository>();
        var result = await repo.GetByCreditorIdAsync(SelectedDebtor.CreditorId);
        if (result.Success && result.Data != null)
        {
            foreach (var v in result.Data)
            {
                SelectedDebtorVehicles.Add(v);
            }
        }
    }

    public DebtorManagementViewModel()
    {
        _services = App.Services;
        _creditorRepo = _services.GetRequiredService<ICreditorRepository>();
        _repaymentRepo = _services.GetRequiredService<ICreditorRepaymentRepository>();
        _dsmRepo = _services.GetRequiredService<IDsmEntryRepository>();
        _printService = _services.GetRequiredService<PrintService>();
        _excelExportService = _services.GetRequiredService<ExcelExportService>();
        _dbContext = _services.GetRequiredService<FuelProDbContext>();
        _collectionTypeService = _services.GetService<ICollectionTypeService>();
        _featureService = _services.GetService<IFeatureToggleService>();
        _shiftCycleService = _services.GetService<IShiftCycleService>() ?? new ShiftCycleService();
        _selectedRepaymentShift = "Shift A";

        if (_collectionTypeService != null)
        {
            _collectionTypeService.CollectionTypesChanged += OnCollectionTypesChanged;
        }

        DsmEntryService.DebtorChanged += OnDebtorChanged;

        _ = LoadPaymentModesAsync();
        _ = LoadDataAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DsmEntryService.DebtorChanged -= OnDebtorChanged;
        if (_collectionTypeService != null)
        {
            _collectionTypeService.CollectionTypesChanged -= OnCollectionTypesChanged;
        }
    }

    private void OnDebtorChanged()
    {
        if (_disposed) return;

        Interlocked.Exchange(ref _debtorRefreshPending, 1);
        if (Interlocked.CompareExchange(ref _debtorRefreshDispatchScheduled, 1, 0) != 0)
            return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null
            && !dispatcher.HasShutdownStarted
            && !dispatcher.HasShutdownFinished
            && dispatcher.Thread.IsAlive
            && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(async () =>
            {
                Interlocked.Exchange(ref _debtorRefreshDispatchScheduled, 0);
                await ProcessDebtorRefreshQueueAsync();
            });
        }
        else
        {
            Interlocked.Exchange(ref _debtorRefreshDispatchScheduled, 0);
            _ = ProcessDebtorRefreshQueueAsync();
        }
    }

    private async Task ProcessDebtorRefreshQueueAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _isDebtorRefreshRunning, 1, 0) != 0)
            return;

        try
        {
            while (!_disposed && Interlocked.Exchange(ref _debtorRefreshPending, 0) == 1)
            {
                var preservedDebtorName = LedgerDebtorName;
                var preservedStartDate = LedgerStartDate;
                var preservedEndDate = LedgerEndDate;

                await LoadDataAsync();

                if (!string.IsNullOrWhiteSpace(preservedDebtorName))
                {
                    _suppressLedgerReloadOnNameChange = true;
                    try
                    {
                        if (!string.Equals(LedgerDebtorName, preservedDebtorName, StringComparison.Ordinal))
                        {
                            LedgerDebtorName = preservedDebtorName;
                        }
                        LedgerStartDate = preservedStartDate;
                        LedgerEndDate = preservedEndDate;
                    }
                    finally
                    {
                        _suppressLedgerReloadOnNameChange = false;
                    }

                    await LoadLedgerAsync();
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isDebtorRefreshRunning, 0);
            if (!_disposed && Volatile.Read(ref _debtorRefreshPending) == 1)
            {
                OnDebtorChanged();
            }
        }
    }

    private void OnCollectionTypesChanged()
    {
        System.Windows.Application.Current.Dispatcher.InvokeAsync(async () => await LoadPaymentModesAsync());
    }

    public async Task LoadPaymentModesAsync()
    {
        try
        {
            _paymentModeTidMap.Clear();
            var modes = new List<string> { "Cash" };
            _paymentModeTidMap["Cash"] = false;
            _paymentModeTidMap["Bank Transfer"] = false;
            _paymentModeTidMap["Cheque"] = false;

            if (_collectionTypeService != null)
            {
                var activeTypes = await _collectionTypeService.GetActiveCollectionTypesAsync();
                foreach (var t in activeTypes.Where(t => !t.Code.Equals("CASH_DEPOSIT", StringComparison.OrdinalIgnoreCase) && 
                                                         !t.Code.Equals("CASH_DEPOSIT_BANK", StringComparison.OrdinalIgnoreCase) &&
                                                         !t.DisplayName.Equals("Cash", StringComparison.OrdinalIgnoreCase) &&
                                                         !t.DisplayName.Contains("Cash Deposit", StringComparison.OrdinalIgnoreCase) &&
                                                         !t.DisplayName.Contains("Bank Cash", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!modes.Contains(t.DisplayName))
                    {
                        modes.Add(t.DisplayName);
                    }
                    _paymentModeTidMap[t.DisplayName] = t.HasTidBatch;
                }
            }
            else
            {
                modes.Add("PhonePe"); _paymentModeTidMap["PhonePe"] = true;
                modes.Add("PineLabs Card"); _paymentModeTidMap["PineLabs Card"] = true;
                modes.Add("PetroCard"); _paymentModeTidMap["PetroCard"] = false;
            }
            if (!modes.Contains("Bank Transfer")) modes.Add("Bank Transfer");
            if (!modes.Contains("Cheque")) modes.Add("Cheque");

            PaymentModes.Clear();
            foreach (var m in modes) PaymentModes.Add(m);
            if (!PaymentModes.Contains(SelectedPaymentMode))
            {
                SelectedPaymentMode = PaymentModes.FirstOrDefault() ?? "Cash";
            }
            IsTidBatchRequired = _paymentModeTidMap.TryGetValue(SelectedPaymentMode, out bool req) && req;

            // Load shifts dynamically for repayment: Shift A, Shift B, Shift C
            RepaymentShifts.Clear();
            RepaymentShifts.Add("Shift A");
            RepaymentShifts.Add("Shift B");
            RepaymentShifts.Add("Shift C");
            if (!RepaymentShifts.Contains(SelectedRepaymentShift))
            {
                SelectedRepaymentShift = "Shift A";
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load payment modes for debtor repayment");
        }
    }

    [RelayCommand]
    public async Task LoadDataAsync()
    {
        IsLoading = true;
        try
        {
            using var context = _services.GetRequiredService<FuelProDbContext>();

            var personalDebtorsTask = LoadDsmPersonalDebtorsAsync();
            var creditors = await context.Creditors.ToListAsync();

            var allDebits = await context.DebitEntries
                .AsNoTracking()
                .Where(d => !string.IsNullOrWhiteSpace(d.DebtorName))
                .ToListAsync();

            var allRepayments = await context.CreditorRepayments
                .AsNoTracking()
                .Where(r => !string.IsNullOrWhiteSpace(r.CreditorName))
                .ToListAsync();

            // Auto-register any missing debtor names from DebitEntries or CreditorRepayments into Creditors table
            var knownNames = new HashSet<string>(creditors.Select(c => c.Name.Trim()), StringComparer.OrdinalIgnoreCase);
            bool addedNewCreditors = false;

            var distinctDebitNames = allDebits.Select(d => d.DebtorName.Trim()).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase);
            var distinctRepaymentNames = allRepayments.Select(r => r.CreditorName.Trim()).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase);
            var allDistinctNames = distinctDebitNames.Concat(distinctRepaymentNames).Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var name in allDistinctNames)
            {
                if (!knownNames.Contains(name))
                {
                    var newCreditor = new Creditor
                    {
                        Name = name,
                        IsActive = true,
                        CreatedAt = DateTime.Now
                    };
                    context.Creditors.Add(newCreditor);
                    creditors.Add(newCreditor);
                    knownNames.Add(name);
                    addedNewCreditors = true;
                }
            }

            if (addedNewCreditors)
            {
                await context.SaveChangesAsync();
            }

            // Aggregate totals cleanly in memory (case-insensitive & trimmed)
            var debitsGrouped = allDebits
                .GroupBy(d => d.DebtorName.Trim().ToLower())
                .ToDictionary(g => g.Key, g => g.Sum(d => d.Amount));

            var repaymentsGrouped = allRepayments
                .GroupBy(r => r.CreditorName.Trim().ToLower())
                .ToDictionary(g => g.Key, g => g.Sum(r => r.Amount));

            var openingLookup = await LoadDebtorOpeningBalanceLookupAsync(context);

            await personalDebtorsTask;

            var rows = new List<DebtorDisplayRow>();
            foreach (var c in creditors.Where(c => c.IsActive))
            {
                var key = c.Name.Trim().ToLower();
                debitsGrouped.TryGetValue(key, out var totalDebt);
                repaymentsGrouped.TryGetValue(key, out var totalRepayment);

                double openingBal = openingLookup.Resolve(c.CreditorId, c.Name);

                rows.Add(new DebtorDisplayRow
                {
                    CreditorId = c.CreditorId,
                    Name = c.Name.Trim(),
                    Phone = c.Phone ?? string.Empty,
                    OpeningBalance = openingBal,
                    TotalDebt = totalDebt,
                    TotalRepayment = totalRepayment
                });
            }

            Debtors = new ObservableCollection<DebtorDisplayRow>(rows.OrderBy(r => r.Name));
            
            DebtorsList.Clear();
            foreach (var c in creditors.Where(c => c.IsActive).OrderBy(c => c.Name.Trim()))
            {
                DebtorsList.Add(c);
            }

            UpdateSelectedDebtorInfo();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load debtor details");
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task SaveDebtorAsync()
    {
        if (string.IsNullOrWhiteSpace(NewDebtorName))
        {
            DebtorStatusMessage = "❌ Debtor Name is required.";
            return;
        }

        try
        {
            using var context = App.Services.GetRequiredService<FuelProDbContext>();
            string newName = NewDebtorName.Trim();

            if (IsEditingDebtor && EditingDebtorId.HasValue)
            {
                var existingCreditor = await context.Creditors.FindAsync(EditingDebtorId.Value);
                if (existingCreditor == null)
                {
                    DebtorStatusMessage = "❌ Debtor not found.";
                    return;
                }

                string oldName = existingCreditor.Name?.Trim() ?? "";
                existingCreditor.Name = newName;
                existingCreditor.Phone = string.IsNullOrWhiteSpace(NewDebtorPhone) ? null : NewDebtorPhone.Trim();
                existingCreditor.IsActive = true;

                // Cascade name changes if renamed
                if (!string.IsNullOrEmpty(oldName) && !oldName.Equals(newName, StringComparison.OrdinalIgnoreCase))
                {
                    var matchingDebits = await context.DebitEntries
                        .Where(d => d.DebtorName == oldName)
                        .ToListAsync();
                    foreach (var d in matchingDebits) d.DebtorName = newName;

                    var matchingRepayments = await context.CreditorRepayments
                        .Where(r => r.CreditorName == oldName)
                        .ToListAsync();
                    foreach (var r in matchingRepayments) r.CreditorName = newName;
                }

                // Query all existing debit entries for this debtor to determine historical date-partitioned balance
                var existingDebits = await context.DebitEntries
                    .Include(d => d.DsmEntry)
                        .ThenInclude(e => e.Shift)
                    .Where(d => d.DebtorName == newName)
                    .ToListAsync();

                // Query all existing repayments for this debtor
                var existingRepayments = await context.CreditorRepayments
                    .Where(r => r.CreditorName == newName)
                    .ToListAsync();

                // 1. Resolve Debit Dates and check for unresolvable dates
                var debitsWithDate = new List<(DebitEntry Entry, DateTime Date, DateTime CreatedAt)>();
                foreach (var d in existingDebits)
                {
                    DateTime rawDate = d.CreatedAt != default
                        ? d.CreatedAt
                        : (d.DsmEntry?.Shift?.ShiftDate ?? d.DsmEntry?.CreatedAt ?? default);

                    if (rawDate == default)
                    {
                        DebtorStatusMessage = "❌ Cannot calculate historical debt balance: unresolvable transaction date found.";
                        return;
                    }
                    debitsWithDate.Add((d, rawDate.Date, d.CreatedAt != default ? d.CreatedAt : rawDate));
                }

                // 2. Resolve Repayment Dates and check for unresolvable dates
                var repaymentsWithDate = new List<(CreditorRepayment Repayment, DateTime Date, DateTime CreatedAt)>();
                foreach (var r in existingRepayments)
                {
                    DateTime rawDate = r.RepaymentDate != default
                        ? r.RepaymentDate
                        : (r.CreatedAt != default ? r.CreatedAt : default);

                    if (rawDate == default)
                    {
                        DebtorStatusMessage = "❌ Cannot calculate historical repayment balance: unresolvable repayment date found.";
                        return;
                    }
                    repaymentsWithDate.Add((r, rawDate.Date, r.CreatedAt != default ? r.CreatedAt : rawDate));
                }

                // 3. Date-partitioned Debt Adjustment Calculation
                DateTime debtTargetDate = EditDebtDate.Date;
                var debitsOnOrBefore = debitsWithDate.Where(x => x.Date <= debtTargetDate).ToList();
                double existingDebtOnOrBefore = debitsOnOrBefore.Sum(x => x.Entry.Amount);
                double debtDiff = EditTotalDebt - existingDebtOnOrBefore;

                if (Math.Abs(debtDiff) > 0.01)
                {
                    var latestDsm = await context.DsmEntries.OrderByDescending(e => e.CreatedAt).FirstOrDefaultAsync();
                    int dsmId = latestDsm?.DsmEntryId ?? 1;

                    // Ensure deterministic chronological ordering on debtTargetDate:
                    // The adjustment establishes the target balance AFTER all existing transactions on debtTargetDate.
                    var sameDayDebits = debitsOnOrBefore.Where(x => x.Date == debtTargetDate).ToList();
                    DateTime adjustmentCreatedAt;
                    if (sameDayDebits.Any())
                    {
                        var maxSameDayTime = sameDayDebits.Max(x => x.CreatedAt);
                        adjustmentCreatedAt = maxSameDayTime.AddSeconds(1);
                    }
                    else
                    {
                        adjustmentCreatedAt = debtTargetDate.Add(DateTime.Now.TimeOfDay);
                    }

                    context.DebitEntries.Add(new DebitEntry
                    {
                        DsmEntryId = dsmId,
                        DebtorName = newName,
                        Amount = debtDiff,
                        PaymentMethod = "Credit",
                        Remarks = string.IsNullOrWhiteSpace(EditEntryDetails) ? "Profile Balance Adjustment" : EditEntryDetails.Trim(),
                        CreatedAt = adjustmentCreatedAt
                    });
                }

                // 4. Date-partitioned Repayment Adjustment Calculation
                DateTime repaymentTargetDate = EditRepaymentDate.Date;
                var repaymentsOnOrBefore = repaymentsWithDate.Where(x => x.Date <= repaymentTargetDate).ToList();
                double existingRepaymentsOnOrBefore = repaymentsOnOrBefore.Sum(x => x.Repayment.Amount);
                double repaymentDiff = EditRepaidAmount - existingRepaymentsOnOrBefore;

                if (Math.Abs(repaymentDiff) > 0.01)
                {
                    // Ensure deterministic chronological ordering on repaymentTargetDate:
                    var sameDayRepayments = repaymentsOnOrBefore.Where(x => x.Date == repaymentTargetDate).ToList();
                    DateTime adjustmentRepaymentDate;
                    if (sameDayRepayments.Any())
                    {
                        var maxSameDayTime = sameDayRepayments.Max(x => x.CreatedAt);
                        adjustmentRepaymentDate = maxSameDayTime.AddSeconds(1);
                    }
                    else
                    {
                        adjustmentRepaymentDate = repaymentTargetDate.Add(DateTime.Now.TimeOfDay);
                    }

                    context.CreditorRepayments.Add(new CreditorRepayment
                    {
                        CreditorName = newName,
                        Amount = repaymentDiff,
                        PaymentMode = "Adjustment",
                        RepaymentDate = adjustmentRepaymentDate,
                        CreatedAt = DateTime.Now,
                        ChequeNo = string.IsNullOrWhiteSpace(EditEntryDetails) ? "Profile Repayment Adjustment" : EditEntryDetails.Trim()
                    });
                }

                await context.SaveChangesAsync();

                DebtorStatusMessage = "✅ Debtor updated successfully!";
                DsmEntryService.RaiseDebtorChanged();
                DsmEntryService.RaiseDsmEntryChanged();
                _ = Task.Run(async () =>
                {
                    try { await App.Services.GetRequiredService<SyncEngine>().ForceSyncAsync(); } catch { }
                });
                CancelEditDebtor();
                await LoadDataAsync();
            }
            else
            {
                var existing = await context.Creditors.FirstOrDefaultAsync(c => c.Name.ToLower() == newName.ToLower());
                if (existing != null)
                {
                    existing.IsActive = true;
                    if (!string.IsNullOrWhiteSpace(NewDebtorPhone)) existing.Phone = NewDebtorPhone.Trim();
                }
                else
                {
                    context.Creditors.Add(new Creditor
                    {
                        Name = newName,
                        Phone = string.IsNullOrWhiteSpace(NewDebtorPhone) ? null : NewDebtorPhone.Trim(),
                        IsActive = true,
                        CreatedAt = DateTime.Now
                    });
                }
                await context.SaveChangesAsync();

                DebtorStatusMessage = "✅ Debtor added successfully!";
                NewDebtorName = "";
                NewDebtorPhone = "";
                DsmEntryService.RaiseDebtorChanged();
                _ = Task.Run(async () =>
                {
                    try { await App.Services.GetRequiredService<SyncEngine>().ForceSyncAsync(); } catch { }
                });
                await LoadDataAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save debtor master");
            DebtorStatusMessage = $"❌ Error: {ex.Message}";
        }
    }

    [RelayCommand]
    private void EditDebtor(DebtorDisplayRow? row)
    {
        if (row == null) return;
        EditingDebtorId = row.CreditorId;
        NewDebtorName = row.Name;
        NewDebtorPhone = row.Phone;
        EditingDebtorOpeningBalance = row.OpeningBalance;
        EditTotalDebt = row.TotalDebt;
        EditRepaidAmount = row.TotalRepayment;
        EditDebtDate = DateTime.Today;
        EditRepaymentDate = DateTime.Today;
        EditEntryDetails = "Profile Edit Adjustment";
        IsEditingDebtor = true;
        DebtorFormTitle = "Edit Debtor Profile";
        DebtorButtonContent = "Update Profile";
        DebtorStatusMessage = "";
    }

    [RelayCommand]
    private void CancelEditDebtor()
    {
        EditingDebtorId = null;
        NewDebtorName = "";
        NewDebtorPhone = "";
        EditingDebtorOpeningBalance = 0;
        EditTotalDebt = 0;
        EditRepaidAmount = 0;
        EditDebtDate = DateTime.Today;
        EditRepaymentDate = DateTime.Today;
        EditEntryDetails = "Profile Edit Adjustment";
        IsEditingDebtor = false;
        DebtorFormTitle = "Add New Debtor";
        DebtorButtonContent = "Save Debtor";
        DebtorStatusMessage = "";
    }

    [RelayCommand]
    private async Task DeleteDebtorAsync(DebtorDisplayRow? row)
    {
        if (row == null) return;

        var confirm = MessageBox.Show(
            $"Are you sure you want to delete debtor '{row.Name}'?\nThis will hide the debtor from new transactions.",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        
        if (confirm != MessageBoxResult.Yes) return;

        var result = await _creditorRepo.SoftDeleteAsync(row.CreditorId);
        if (result.Success)
        {
            DebtorStatusMessage = "✅ Debtor deleted successfully.";
            if (IsEditingDebtor && EditingDebtorId == row.CreditorId)
            {
                CancelEditDebtor();
            }
            DsmEntryService.RaiseDebtorChanged();
            _ = Task.Run(async () =>
            {
                try { await App.Services.GetRequiredService<SyncEngine>().ForceSyncAsync(); } catch { }
            });
            await LoadDataAsync();
        }
        else
        {
            DebtorStatusMessage = $"❌ {result.Error}";
        }
    }

    [RelayCommand]
    private async Task AddRepaymentAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedDebtorName))
        {
            RepaymentStatus = "❌ Debtor Name is required.";
            return;
        }

        if (RepaymentAmount <= 0)
        {
            RepaymentStatus = "❌ Amount must be greater than zero.";
            return;
        }

        try
        {
            using var context = App.Services.GetRequiredService<FuelProDbContext>();
            var debtorName = SelectedDebtorName.Trim();

            // Ensure debtor is recorded in Creditors table
            var existingCreditor = await context.Creditors.FirstOrDefaultAsync(c => c.Name.ToLower() == debtorName.ToLower());
            if (existingCreditor == null)
            {
                context.Creditors.Add(new Creditor
                {
                    Name = debtorName,
                    IsActive = true,
                    CreatedAt = DateTime.Now
                });
                await context.SaveChangesAsync();
            }

            string shiftNumber = _shiftCycleService.NormalizeShiftType(SelectedRepaymentShift);
            DateTime finalRepaymentDate = SettlementWindowResolver.GetRepaymentDateTime(RepaymentDate, shiftNumber);

            var repayment = new CreditorRepayment
            {
                CreditorName = debtorName,
                PaymentMode = SelectedPaymentMode,
                ChequeNo = string.IsNullOrWhiteSpace(ChequeNumber) ? null : ChequeNumber.Trim(),
                RepaymentDate = finalRepaymentDate,
                Amount = RepaymentAmount,
                CreatedAt = DateTime.Now,
                ShiftNumber = shiftNumber,
                CardTid = IsTidBatchRequired ? CardTid?.Trim() : null,
                CardBatch = IsTidBatchRequired ? CardBatch?.Trim() : null,
                Denom500 = SelectedPaymentMode == "Cash" ? (Denom500 ?? 0) : 0,
                Denom200 = SelectedPaymentMode == "Cash" ? (Denom200 ?? 0) : 0,
                Denom100 = SelectedPaymentMode == "Cash" ? (Denom100 ?? 0) : 0,
                Denom50 = SelectedPaymentMode == "Cash" ? (Denom50 ?? 0) : 0,
                Denom20 = SelectedPaymentMode == "Cash" ? (Denom20 ?? 0) : 0,
                Denom10 = SelectedPaymentMode == "Cash" ? (Denom10 ?? 0) : 0,
                Coins = SelectedPaymentMode == "Cash" ? (Coins ?? 0) : 0
            };

            context.CreditorRepayments.Add(repayment);
            await context.SaveChangesAsync();

            RepaymentStatus = "✅ Repayment logged successfully!";
            RepaymentAmount = 0;
            ChequeNumber = "";
            CardTid = "";
            CardBatch = "";
            Denom500 = null;
            Denom200 = null;
            Denom100 = null;
            Denom50 = null;
            Denom20 = null;
            Denom10 = null;
            Coins = null;

            DsmEntryService.RaiseDebtorChanged();
            DsmEntryService.RaiseDsmEntryChanged();

            // Background trigger sync engine so repayment pushes immediately to cloud
            _ = Task.Run(async () =>
            {
                try { await App.Services.GetRequiredService<SyncEngine>().ForceSyncAsync(); } catch { }
            });

            await LoadDataAsync();
            if (!string.IsNullOrEmpty(LedgerDebtorName) && LedgerDebtorName.Equals(debtorName, StringComparison.OrdinalIgnoreCase))
            {
                await LoadLedgerAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to add creditor repayment");
            RepaymentStatus = $"❌ Error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task AddChequeBounceChargeAsync()
    {
        if (!IsManagerOnly)
        {
            BounceStatusMessage = "❌ Only managers can add cheque bounce charges.";
            return;
        }

        if (string.IsNullOrWhiteSpace(BounceDebtorName))
        {
            BounceStatusMessage = "❌ Debtor Name is required.";
            return;
        }

        if (BounceChargeAmount <= 0)
        {
            BounceStatusMessage = "❌ Bounce charge amount must be greater than zero.";
            return;
        }

        try
        {
            var services = _services ?? App.Services;
            using var context = services.GetRequiredService<FuelProDbContext>();
            var debtorName = BounceDebtorName.Trim();

            var existingCreditor = await context.Creditors
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Name.Trim().ToLower() == debtorName.ToLower());
            var canonicalDebtorName = existingCreditor?.Name ?? debtorName;

            var latestDsm = await context.DsmEntries
                .Where(e => !e.ReconciledToPumpId.HasValue)
                .OrderByDescending(e => e.DsmEntryId)
                .FirstOrDefaultAsync()
                ?? await context.DsmEntries
                    .OrderByDescending(e => e.DsmEntryId)
                    .FirstOrDefaultAsync();
            if (latestDsm == null)
            {
                BounceStatusMessage = "❌ No DSM entry exists yet to link this cheque bounce charge.";
                return;
            }

            var chequeNo = string.IsNullOrWhiteSpace(BounceChequeNumber) ? null : BounceChequeNumber.Trim();
            var extraNote = string.IsNullOrWhiteSpace(BounceRemarks) ? null : BounceRemarks.Trim();
            var effectiveRemarks = string.IsNullOrWhiteSpace(extraNote)
                ? "Cheque Bounce Charges"
                : $"Cheque Bounce Charges - {extraNote}";
            var entryTimestamp = BounceChargeDate.Date == DateTime.Today
                ? DateTime.Now
                : BounceChargeDate.Date.AddHours(12);

            var bounceDebit = new DebitEntry
            {
                DsmEntryId = latestDsm.DsmEntryId,
                DebtorName = canonicalDebtorName,
                Amount = BounceChargeAmount,
                PaymentMethod = DebitEntry.ChequeBouncePaymentMethod,
                ChequeNo = chequeNo,
                SlipNumber = null,
                VehicleNumber = "",
                Remarks = effectiveRemarks,
                CreatedAt = entryTimestamp
            };

            context.DebitEntries.Add(bounceDebit);
            await context.SaveChangesAsync();

            var auditLogService = services.GetService<IAuditLogService>();
            if (auditLogService != null)
            {
                var currentUser = services.GetService<AuthService>()?.CurrentUser?.Username ?? "Manager";
                await auditLogService.LogAsync(
                    tableName: "DebitEntries",
                    recordId: bounceDebit.DebitId,
                    action: "Insert",
                    fieldName: "ChequeBounceCharges",
                    oldValue: null,
                    newValue: $"{canonicalDebtorName}: ₹{bounceDebit.Amount:F2}" + (chequeNo != null ? $" (Cheque: {chequeNo})" : ""),
                    modifiedBy: currentUser,
                    reason: effectiveRemarks);
            }

            BounceStatusMessage = "✅ Cheque bounce charges added successfully!";
            BounceChargeAmount = 0;
            BounceChequeNumber = "";
            BounceRemarks = "";
            BounceChargeDate = DateTime.Today;

            DsmEntryService.RaiseDebtorChanged();

            _ = Task.Run(async () =>
            {
                try
                {
                    var syncEngine = services.GetService<SyncEngine>();
                    if (syncEngine != null) await syncEngine.ForceSyncAsync();
                }
                catch { }
            });

            await LoadDataAsync();
            if (!string.IsNullOrEmpty(LedgerDebtorName) && LedgerDebtorName.Trim().Equals(canonicalDebtorName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                await LoadLedgerAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to add cheque bounce charges");
            BounceStatusMessage = $"❌ Failed to save cheque bounce charges: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task LoadLedgerAsync()
    {
        if (string.IsNullOrWhiteSpace(LedgerDebtorName))
        {
            LedgerStatus = "Please select a debtor.";
            return;
        }

        LedgerStatus = "Querying ledger...";
        try
        {
            var start = LedgerStartDate.Date;
            var end = LedgerEndDate.Date;
            var name = LedgerDebtorName.Trim();

            using var context = _services.GetRequiredService<FuelProDbContext>();

            // Query all debits for this debtor directly from DebitEntries table
            var rawDebits = await context.DebitEntries
                .Include(d => d.DsmEntry)
                    .ThenInclude(e => e.Shift)
                .AsNoTracking()
                .ToListAsync();

            var allDebits = rawDebits
                .Where(d => !string.IsNullOrWhiteSpace(d.DebtorName) && d.DebtorName.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(d => {
                    bool isManualAdjustment = DebitEntry.IsChequeBounceCharge(d) || (d.Remarks != null &&
                        (d.Remarks.StartsWith("Profile", StringComparison.OrdinalIgnoreCase) ||
                         d.Remarks.IndexOf("Adjustment", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         d.Remarks.IndexOf("Opening", StringComparison.OrdinalIgnoreCase) >= 0));

                    DateTime? shiftDate = (!isManualAdjustment) ? d.DsmEntry?.Shift?.ShiftDate : null;
                    DateTime? dsmEntryCreatedAt = d.DsmEntry?.CreatedAt;
                    DateTime date = (shiftDate.HasValue && shiftDate.Value != default && shiftDate.Value != DateTime.MinValue)
                        ? shiftDate.Value
                        : (d.CreatedAt != default && d.CreatedAt != DateTime.MinValue 
                            ? d.CreatedAt 
                            : (dsmEntryCreatedAt.HasValue && dsmEntryCreatedAt.Value != default && dsmEntryCreatedAt.Value != DateTime.MinValue 
                                ? dsmEntryCreatedAt.Value 
                                : DateTime.Today));
                    return (Date: date, Debit: d, PumpId: d.DsmEntry?.PumpId ?? 0);
                })
                .ToList();

            // Query all repayments for this debtor directly from CreditorRepayments table
            var rawRepayments = await context.CreditorRepayments
                .AsNoTracking()
                .ToListAsync();

            var allRepayments = rawRepayments
                .Where(r => !string.IsNullOrWhiteSpace(r.CreditorName) && r.CreditorName.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // 1. Fetch historical opening balance using the same shared lookup as LoadDataAsync
            var creditor = await context.Creditors
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Name.Trim().ToLower() == name.ToLower());

            var openingLookup = await LoadDebtorOpeningBalanceLookupAsync(context);
            double historicalOpening = openingLookup.Resolve(creditor?.CreditorId, name);

            // 2. Calculate period opening balance before start date:
            // Period Opening Balance = Historical Opening Balance + prior operational debits - prior repayments
            double openingDebits = allDebits.Where(x => x.Date.Date < start).Sum(x => (double)x.Debit.Amount);
            double openingCredits = allRepayments.Where(r => (r.RepaymentDate != default ? r.RepaymentDate.Date : (r.CreatedAt != default ? r.CreatedAt.Date : DateTime.Today)) < start).Sum(r => r.Amount);
            double openingBalance = historicalOpening + openingDebits - openingCredits;

            // Check day lock status
            var dayLockService = _services.GetRequiredService<IDayLockService>();
            var auth = _services.GetRequiredService<AuthService>();
            var isOwner = auth.CurrentUser?.IsOwner ?? false;

            var uniqueDates = allDebits.Select(x => x.Date.Date)
                .Concat(allRepayments.Select(r => (r.RepaymentDate != default ? r.RepaymentDate.Date : (r.CreatedAt != default ? r.CreatedAt.Date : DateTime.Today))))
                .Distinct()
                .ToList();
            var dayLocks = new Dictionary<DateTime, bool>();
            foreach (var d in uniqueDates)
            {
                dayLocks[d] = await dayLockService.IsDateLockedAsync(d);
            }

            var currentDebits = allDebits
                .Where(x => x.Date.Date >= start && x.Date.Date <= end)
                .Select(x => {
                    bool isLocked = dayLocks.TryGetValue(x.Date.Date, out bool locked) && locked;
                    bool within48Hours = (DateTime.Now - (x.Debit.CreatedAt == default ? x.Date : x.Debit.CreatedAt)).TotalHours <= 48;
                    bool canEdit = isOwner || (!isLocked && within48Hours);

                    bool isChequeBounce = DebitEntry.IsChequeBounceCharge(x.Debit);
                    var slipStr = !string.IsNullOrWhiteSpace(x.Debit.SlipNumber) ? x.Debit.SlipNumber : x.Debit.ChequeNo;
                    var details = new List<string>();
                    if (!string.IsNullOrWhiteSpace(slipStr))
                        details.Add(isChequeBounce ? $"Cheque No: {slipStr}" : $"Slip: {slipStr}");
                    if (!isChequeBounce && !string.IsNullOrWhiteSpace(x.Debit.VehicleNumber))
                        details.Add($"Vehicle: {x.Debit.VehicleNumber}");
                    if (isChequeBounce)
                    {
                        if (!string.IsNullOrWhiteSpace(x.Debit.Remarks))
                        {
                            var note = x.Debit.Remarks.Trim();
                            const string prefix = "Cheque Bounce Charges - ";
                            if (note.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                                note = note.Substring(prefix.Length).Trim();
                            else if (string.Equals(note, "Cheque Bounce Charges", StringComparison.OrdinalIgnoreCase))
                                note = string.Empty;

                            if (!string.IsNullOrWhiteSpace(note))
                                details.Add(note);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(x.Debit.Remarks) && x.Debit.Remarks != "Credit")
                    {
                        details.Add(x.Debit.Remarks);
                    }
                    string detailsStr = details.Count > 0 ? $" ({string.Join(", ", details)})" : "";

                    return new LedgerTransactionRow
                    {
                        Date = x.Date.Date,
                        Shift = isChequeBounce ? "—" : (x.Debit.DsmEntry?.Shift?.ShiftType ?? "—"),
                        Description = isChequeBounce ? $"Cheque Bounce Charges{detailsStr}" : $"Debt{detailsStr}",
                        Debit = x.Debit.Amount,
                        Credit = 0,
                        TransactionType = "Debt",
                        TransactionId = x.Debit.DebitId,
                        SlipNumber = slipStr,
                        Remarks = x.Debit.Remarks,
                        VehicleNumber = x.Debit.VehicleNumber,
                        Amount = x.Debit.Amount,
                        CreatedAt = x.Debit.CreatedAt == default ? x.Date : x.Debit.CreatedAt,
                        CanEdit = canEdit,
                        PaymentMode = x.Debit.PaymentMethod
                    };
                })
                .ToList();

            var currentCredits = allRepayments
                .Select(r => new {
                    Repayment = r,
                    Date = (r.RepaymentDate != default ? r.RepaymentDate.Date : (r.CreatedAt != default ? r.CreatedAt.Date : DateTime.Today))
                })
                .Where(x => x.Date >= start && x.Date <= end)
                .Select(x => {
                    var r = x.Repayment;
                    bool canEdit = true;
                    return new LedgerTransactionRow
                    {
                        Date = x.Date,
                        Shift = !string.IsNullOrWhiteSpace(r.ShiftNumber) ? r.ShiftNumber : "—",
                        Description = $"Repayment ({r.PaymentMode}){(string.IsNullOrEmpty(r.ChequeNo) ? "" : $" [Ref: {r.ChequeNo}]")}",
                        Debit = 0,
                        Credit = r.Amount,
                        TransactionType = "Repayment",
                        TransactionId = r.CreditorRepaymentId,
                        SlipNumber = r.ChequeNo,
                        Remarks = "Repayment",
                        Amount = r.Amount,
                        CreatedAt = r.CreatedAt != default ? r.CreatedAt : x.Date,
                        CanEdit = canEdit
                    };
                })
                .ToList();

            var merged = currentDebits
                .Concat(currentCredits)
                .OrderBy(t => t.Date)
                .ThenBy(t => t.CreatedAt)
                .ToList();

            double running = openingBalance;
            var finalRows = new List<LedgerTransactionRow>();
            
            // Add opening balance row
            finalRows.Add(new LedgerTransactionRow
            {
                Date = start,
                Shift = "—",
                Description = (historicalOpening > 0 && openingDebits == 0 && openingCredits == 0)
                    ? "Historical Opening Balance"
                    : "Opening Balance",
                Debit = 0,
                Credit = 0,
                RunningBalance = openingBalance,
                CanEdit = false
            });

            foreach (var t in merged)
            {
                running += t.Debit - t.Credit;
                t.RunningBalance = running;
                finalRows.Add(t);
            }

            LedgerTransactions = new ObservableCollection<LedgerTransactionRow>(finalRows);
            LedgerOutstandingBalance = running;
            LedgerOpeningBalance = openingBalance;
            LedgerTotalDebt = merged.Sum(t => t.Debit);
            LedgerTotalRepayments = merged.Sum(t => t.Credit);

            // Update all-time debtor totals
            var debtorRow = Debtors.FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (debtorRow != null)
            {
                SelectedLedgerDebtorAllTimeDebt = debtorRow.TotalDebt;
                SelectedLedgerDebtorAllTimeRepaid = debtorRow.TotalRepayment;
                SelectedLedgerDebtorAllTimeOutstanding = debtorRow.OutstandingBalance;
            }
            else
            {
                SelectedLedgerDebtorAllTimeDebt = allDebits.Sum(x => x.Debit.Amount);
                SelectedLedgerDebtorAllTimeRepaid = allRepayments.Sum(r => r.Amount);
                SelectedLedgerDebtorAllTimeOutstanding = historicalOpening + SelectedLedgerDebtorAllTimeDebt - SelectedLedgerDebtorAllTimeRepaid;
            }

            LedgerStatus = "";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load debtor ledger database records");
            LedgerStatus = $"❌ Query failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void PrintLedger()
    {
        if (string.IsNullOrWhiteSpace(LedgerDebtorName))
        {
            MessageBox.Show("Please select a debtor first.", "Print Ledger", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (LedgerTransactions == null || LedgerTransactions.Count == 0)
        {
            MessageBox.Show("No transactions to print. Please generate the ledger first.", "Print Ledger", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var debtorRow = Debtors.FirstOrDefault(d => d.Name.Equals(LedgerDebtorName, StringComparison.OrdinalIgnoreCase));
            var printRows = LedgerTransactions.Select(t => new DebtorLedgerPrintRow
            {
                Date = t.Date.ToString("dd-MMM-yyyy"),
                Shift = t.Shift,
                Description = t.Description,
                Debit = t.Debit,
                Credit = t.Credit,
                RunningBalance = t.RunningBalance
            }).ToList();

            var printData = new DebtorLedgerPrintData
            {
                DebtorName = LedgerDebtorName,
                DebtorPhone = debtorRow?.Phone ?? "N/A",
                StartDate = LedgerStartDate.ToString("dd-MMM-yyyy"),
                EndDate = LedgerEndDate.ToString("dd-MMM-yyyy"),
                OpeningBalance = LedgerOpeningBalance,
                TotalDebt = LedgerTotalDebt,
                TotalRepayments = LedgerTotalRepayments,
                ClosingBalance = LedgerOutstandingBalance,
                Transactions = printRows
            };

            _printService.PrintDebtorLedger(printData);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to print debtor statement");
            MessageBox.Show($"Print failed: {ex.Message}", "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void StartEditVehicle(DebtorVehicle? vehicle)
    {
        if (vehicle == null) return;
        EditingVehicleId = vehicle.DebtorVehicleId;
        NewVehicleNumber = vehicle.VehicleNumber;
        VehicleButtonContent = "Update";
        VehicleStatusMessage = "";
    }

    [RelayCommand]
    private void CancelEditVehicle()
    {
        EditingVehicleId = null;
        NewVehicleNumber = "";
        VehicleButtonContent = "Add";
        VehicleStatusMessage = "";
    }

    [RelayCommand]
    private async Task AddVehicleAsync()
    {
        if (SelectedDebtor == null) return;
        if (string.IsNullOrWhiteSpace(NewVehicleNumber))
        {
            VehicleStatusMessage = "❌ Vehicle number is required.";
            return;
        }

        var repo = App.Services.GetRequiredService<IDebtorVehicleRepository>();
        if (EditingVehicleId.HasValue)
        {
            var result = await repo.UpdateVehicleNumberAsync(EditingVehicleId.Value, NewVehicleNumber.Trim().ToUpper());
            if (result.Success)
            {
                VehicleStatusMessage = "✅ Vehicle updated successfully!";
                CancelEditVehicle();
                await LoadSelectedDebtorVehiclesAsync();
            }
            else
            {
                VehicleStatusMessage = $"❌ {result.Error}";
            }
        }
        else
        {
            var vehicle = new DebtorVehicle
            {
                CreditorId = SelectedDebtor.CreditorId,
                VehicleNumber = NewVehicleNumber.Trim().ToUpper(),
                IsActive = true,
                CreatedAt = DateTime.Now
            };

            var result = await repo.AddAsync(vehicle);
            if (result.Success)
            {
                VehicleStatusMessage = "✅ Vehicle added successfully!";
                NewVehicleNumber = "";
                await LoadSelectedDebtorVehiclesAsync();
            }
            else
            {
                VehicleStatusMessage = $"❌ {result.Error}";
            }
        }
    }

    [RelayCommand]
    private async Task DeleteVehicleAsync(DebtorVehicle? vehicle)
    {
        if (vehicle == null) return;
        var confirm = MessageBox.Show(
            $"Are you sure you want to delete vehicle '{vehicle.VehicleNumber}'?",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var repo = App.Services.GetRequiredService<IDebtorVehicleRepository>();
        var result = await repo.DeleteAsync(vehicle.DebtorVehicleId);
        if (result.Success)
        {
            VehicleStatusMessage = "✅ Vehicle deleted successfully.";
            await LoadSelectedDebtorVehiclesAsync();
        }
        else
        {
            VehicleStatusMessage = $"❌ {result.Error}";
        }
    }

    [RelayCommand]
    private void StartEditTransaction(LedgerTransactionRow? tx)
    {
        if (tx == null || !tx.CanEdit) return;
        SelectedTransaction = tx;
        EditTxDate = tx.Date;
        EditTxAmount = tx.Amount;
        EditTxSlipNumber = tx.SlipNumber;
        EditTxVehicleNumber = tx.VehicleNumber;
        EditTxRemarks = tx.Remarks;
        EditReason = "";
        EditTxStatusMessage = "";
        IsEditingTransaction = true;
    }

    [RelayCommand]
    private void CancelEditTransaction()
    {
        SelectedTransaction = null;
        EditTxDate = DateTime.Today;
        IsEditingTransaction = false;
        EditReason = "";
        EditTxStatusMessage = "";
    }

    [RelayCommand]
    private async Task DeleteTransactionAsync(LedgerTransactionRow? tx)
    {
        if (tx == null || !tx.CanEdit) return;

        var confirm = MessageBox.Show(
            $"Are you sure you want to delete this {tx.TransactionType} transaction of amount ₹{tx.Amount:F2}?\nThis action cannot be undone.",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        
        if (confirm != MessageBoxResult.Yes) return;

        var auth = App.Services.GetRequiredService<AuthService>();
        var currentUser = auth.CurrentUser?.Username ?? "Unknown";
        var isOwner = auth.CurrentUser?.IsOwner ?? false;

        try
        {
            using var context = App.Services.GetRequiredService<FuelProDbContext>();
            var auditLogService = App.Services.GetRequiredService<IAuditLogService>();
            var reasonStr = isOwner ? "Deleted by Owner" : (tx.TransactionType == "Repayment" ? "Deleted by Manager" : "Deleted by Manager within 48h");

            if (tx.TransactionType == "Debt")
            {
                var entry = await context.DebitEntries.FindAsync(tx.TransactionId);
                if (entry != null)
                {
                    var parentDsmEntryId = entry.DsmEntryId;
                    var deletedAmount = (decimal)entry.Amount;
                    context.DebitEntries.Remove(entry);

                    var parentDsm = await context.DsmEntries
                        .Include(e => e.DebitEntries)
                        .FirstOrDefaultAsync(e => e.DsmEntryId == parentDsmEntryId);
                    if (parentDsm != null)
                    {
                        var remainingDebits = parentDsm.DebitEntries
                            .Where(d => d.DebitId != entry.DebitId)
                            .Sum(d => (decimal)d.Amount);
                        parentDsm.TotalCreditors = remainingDebits;
                        parentDsm.TotalCollection = parentDsm.TotalInDirect + remainingDebits;
                        parentDsm.Mismatch = parentDsm.Mismatch - deletedAmount;
                        parentDsm.UpdatedAt = DateTime.Now;
                    }

                    await context.SaveChangesAsync();

                    await auditLogService.LogAsync(
                        tableName: "DebitEntries",
                        recordId: entry.DebitId,
                        action: "Delete",
                        fieldName: "All",
                        oldValue: entry.Amount.ToString("F2"),
                        newValue: null,
                        modifiedBy: currentUser,
                        reason: reasonStr
                    );
                }
            }
            else if (tx.TransactionType == "Repayment")
            {
                var repayment = await context.CreditorRepayments.FindAsync(tx.TransactionId);
                if (repayment != null)
                {
                    context.CreditorRepayments.Remove(repayment);
                    await context.SaveChangesAsync();

                    await auditLogService.LogAsync(
                        tableName: "CreditorRepayments",
                        recordId: repayment.CreditorRepaymentId,
                        action: "Delete",
                        fieldName: "All",
                        oldValue: repayment.Amount.ToString("F2"),
                        newValue: null,
                        modifiedBy: currentUser,
                        reason: reasonStr
                    );
                }
            }

            DsmEntryService.RaiseDebtorChanged();
            DsmEntryService.RaiseDsmEntryChanged();
            await LoadDataAsync();
            await LoadLedgerAsync();
            var syncEngine = App.Services.GetService<FuelPro.Sync.SyncEngine>();
            if (syncEngine != null) _ = syncEngine.ForceSyncAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete transaction");
            MessageBox.Show($"❌ Delete failed: {ex.Message}", "Delete Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task SaveTransactionEditAsync()
    {
        if (SelectedTransaction == null) return;

        if (EditTxAmount <= 0)
        {
            EditTxStatusMessage = "❌ Amount must be greater than zero.";
            return;
        }

        var auth = App.Services.GetRequiredService<AuthService>();
        var isOwner = auth.CurrentUser?.IsOwner ?? false;

        if (isOwner && string.IsNullOrWhiteSpace(EditReason))
        {
            EditTxStatusMessage = "❌ Owner edits require a justification reason.";
            return;
        }

        try
        {
            if (SelectedTransaction.TransactionType == "Debt")
            {
                using var context = App.Services.GetRequiredService<FuelProDbContext>();
                var entry = await context.DebitEntries.FindAsync(SelectedTransaction.TransactionId);
                if (entry != null)
                {
                    var auditLogService = App.Services.GetRequiredService<IAuditLogService>();
                    var currentUser = auth.CurrentUser?.Username ?? "Unknown";

                    var changes = new Dictionary<string, (string? oldVal, string? newVal)>();
                    DateTime currentEntryDate = entry.CreatedAt != default ? entry.CreatedAt.Date : SelectedTransaction.Date.Date;
                    if (EditTxDate.Date != currentEntryDate)
                    {
                        changes["CreatedAt"] = (currentEntryDate.ToString("yyyy-MM-dd"), EditTxDate.Date.ToString("yyyy-MM-dd"));
                        var timeOfDay = entry.CreatedAt != default ? entry.CreatedAt.TimeOfDay : DateTime.Now.TimeOfDay;
                        entry.CreatedAt = EditTxDate.Date.Add(timeOfDay);
                    }
                    if (Math.Abs(entry.Amount - EditTxAmount) > 0.01)
                    {
                        changes["Amount"] = (entry.Amount.ToString("F2"), EditTxAmount.ToString("F2"));
                        entry.Amount = EditTxAmount;
                    }
                    if (DebitEntry.IsChequeBounceCharge(entry))
                    {
                        if (entry.ChequeNo != EditTxSlipNumber)
                        {
                            changes["ChequeNo"] = (entry.ChequeNo, EditTxSlipNumber);
                            entry.ChequeNo = EditTxSlipNumber;
                        }
                    }
                    else if (entry.SlipNumber != EditTxSlipNumber)
                    {
                        changes["SlipNumber"] = (entry.SlipNumber, EditTxSlipNumber);
                        entry.SlipNumber = EditTxSlipNumber;
                    }
                    if (entry.VehicleNumber != EditTxVehicleNumber)
                    {
                        changes["VehicleNumber"] = (entry.VehicleNumber, EditTxVehicleNumber);
                        entry.VehicleNumber = EditTxVehicleNumber;
                    }
                    if (entry.Remarks != EditTxRemarks)
                    {
                        changes["Remarks"] = (entry.Remarks, EditTxRemarks);
                        entry.Remarks = EditTxRemarks;
                    }

                    if (changes.Any())
                    {
                        context.DebitEntries.Update(entry);
                        await context.SaveChangesAsync();

                        var reasonStr = isOwner ? EditReason : "Manager edit within 48h";
                        foreach (var change in changes)
                        {
                            await auditLogService.LogAsync(
                                tableName: "DebitEntries",
                                recordId: entry.DebitId,
                                action: "Update",
                                fieldName: change.Key,
                                oldValue: change.Value.oldVal,
                                newValue: change.Value.newVal,
                                modifiedBy: currentUser,
                                reason: reasonStr
                            );
                        }
                    }
                }
            }
            else if (SelectedTransaction.TransactionType == "Repayment")
            {
                using var context = App.Services.GetRequiredService<FuelProDbContext>();
                var repayment = await context.CreditorRepayments.FindAsync(SelectedTransaction.TransactionId);
                if (repayment != null)
                {
                    var auditLogService = App.Services.GetRequiredService<IAuditLogService>();
                    var currentUser = auth.CurrentUser?.Username ?? "Unknown";

                    var changes = new Dictionary<string, (string? oldVal, string? newVal)>();
                    DateTime currentRepaymentDate = repayment.RepaymentDate != default ? repayment.RepaymentDate.Date : SelectedTransaction.Date.Date;
                    if (EditTxDate.Date != currentRepaymentDate)
                    {
                        changes["RepaymentDate"] = (currentRepaymentDate.ToString("yyyy-MM-dd"), EditTxDate.Date.ToString("yyyy-MM-dd"));
                        var timeOfDay = repayment.RepaymentDate != default ? repayment.RepaymentDate.TimeOfDay : DateTime.Now.TimeOfDay;
                        repayment.RepaymentDate = EditTxDate.Date.Add(timeOfDay);
                    }
                    if (Math.Abs(repayment.Amount - EditTxAmount) > 0.01)
                    {
                        changes["Amount"] = (repayment.Amount.ToString("F2"), EditTxAmount.ToString("F2"));
                        repayment.Amount = EditTxAmount;
                    }
                    if (repayment.ChequeNo != EditTxSlipNumber)
                    {
                        changes["ChequeNo"] = (repayment.ChequeNo, EditTxSlipNumber);
                        repayment.ChequeNo = EditTxSlipNumber;
                    }

                    if (changes.Any())
                    {
                        context.CreditorRepayments.Update(repayment);
                        await context.SaveChangesAsync();

                        var reasonStr = isOwner ? EditReason : "Manager edit";
                        foreach (var change in changes)
                        {
                            await auditLogService.LogAsync(
                                tableName: "CreditorRepayments",
                                recordId: repayment.CreditorRepaymentId,
                                action: "Update",
                                fieldName: change.Key,
                                oldValue: change.Value.oldVal,
                                newValue: change.Value.newVal,
                                modifiedBy: currentUser,
                                reason: reasonStr
                            );
                        }
                    }
                }
            }

            IsEditingTransaction = false;
            SelectedTransaction = null;
            EditTxDate = DateTime.Today;
            EditReason = "";
            EditTxStatusMessage = "";

            DsmEntryService.RaiseDebtorChanged();
            DsmEntryService.RaiseDsmEntryChanged();
            await LoadDataAsync();
            await LoadLedgerAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save transaction edit");
            EditTxStatusMessage = $"❌ Save failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportLedgerExcelAsync()
    {
        if (string.IsNullOrWhiteSpace(LedgerDebtorName))
        {
            MessageBox.Show("Please select a debtor first.", "Export Ledger", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (LedgerTransactions == null || LedgerTransactions.Count == 0)
        {
            MessageBox.Show("No transactions to export. Please generate the ledger first.", "Export Ledger", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var debtorRow = Debtors.FirstOrDefault(d => d.Name.Equals(LedgerDebtorName, StringComparison.OrdinalIgnoreCase));
            var printRows = LedgerTransactions.Select(t => new DebtorLedgerPrintRow
            {
                Date = t.Date.ToString("dd-MMM-yyyy"),
                Shift = t.Shift,
                Description = t.Description,
                Debit = t.Debit,
                Credit = t.Credit,
                RunningBalance = t.RunningBalance
            }).ToList();

            var printData = new DebtorLedgerPrintData
            {
                DebtorName = LedgerDebtorName,
                DebtorPhone = debtorRow?.Phone ?? "N/A",
                StartDate = LedgerStartDate.ToString("dd-MMM-yyyy"),
                EndDate = LedgerEndDate.ToString("dd-MMM-yyyy"),
                OpeningBalance = LedgerOpeningBalance,
                TotalDebt = LedgerTotalDebt,
                TotalRepayments = LedgerTotalRepayments,
                ClosingBalance = LedgerOutstandingBalance,
                Transactions = printRows
            };

            var path = await _excelExportService.ExportDebtorLedgerAsync(printData);
            MessageBox.Show($"Ledger statement exported successfully to:\n{path}", "Export Success", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to export debtor ledger to Excel");
            MessageBox.Show($"Export failed: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task ShareOnWhatsAppAsync()
    {
        if (string.IsNullOrWhiteSpace(LedgerDebtorName))
        {
            MessageBox.Show("Please select a debtor first.", "WhatsApp Share", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (LedgerTransactions == null || LedgerTransactions.Count == 0)
        {
            MessageBox.Show("No transactions to share. Please generate the ledger first.", "WhatsApp Share", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var debtorRow = Debtors.FirstOrDefault(d => d.Name.Equals(LedgerDebtorName, StringComparison.OrdinalIgnoreCase));
            var phone = debtorRow?.Phone ?? "";
            
            if (string.IsNullOrWhiteSpace(phone))
            {
                MessageBox.Show("Selected debtor has no mobile number stored. Please update profile.", "WhatsApp Share", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var cleanPhone = new string(phone.Where(char.IsDigit).ToArray());
            if (cleanPhone.Length == 10)
            {
                cleanPhone = "91" + cleanPhone;
            }

            // 1. Generate Statement PDF using Edge headless rendering
            var printRows = LedgerTransactions.Select(t => new DebtorLedgerPrintRow
            {
                Date = t.Date.ToString("dd-MMM-yyyy"),
                Shift = t.Shift,
                Description = t.Description,
                Debit = t.Debit,
                Credit = t.Credit,
                RunningBalance = t.RunningBalance
            }).ToList();

            var printData = new DebtorLedgerPrintData
            {
                DebtorName = LedgerDebtorName,
                DebtorPhone = debtorRow?.Phone ?? "N/A",
                StartDate = LedgerStartDate.ToString("dd-MMM-yyyy"),
                EndDate = LedgerEndDate.ToString("dd-MMM-yyyy"),
                OpeningBalance = LedgerOpeningBalance,
                TotalDebt = LedgerTotalDebt,
                TotalRepayments = LedgerTotalRepayments,
                ClosingBalance = LedgerOutstandingBalance,
                Transactions = printRows
            };

            var pdfPath = _printService.GenerateDebtorLedgerPdf(printData);

            // 2. Copy the PDF path to Windows Clipboard as FileDropList (allowing instant paste/attachment via Ctrl+V)
            var fileList = new System.Collections.Specialized.StringCollection { pdfPath };
            Clipboard.SetFileDropList(fileList);

            // 3. Retrieve Petrol Pump name from DB settings
            var settings = _dbContext.Settings.FirstOrDefault();
            var stationName = settings?.StationDisplayName ?? "Mitali Service Station";

            // 4. Prefill professional message
            var message = $"Hello {LedgerDebtorName},\n\n" +
                          $"Please find your account statement attached for the selected period.\n\n" +
                          $"Kindly verify the statement and contact us if you have any questions.\n\n" +
                          $"Regards,\n" +
                          $"{stationName}";

            var escapedMsg = Uri.EscapeDataString(message);
            bool launchedDesktop = false;

            // 5. Open WhatsApp Desktop with fallback to WhatsApp Web
            try
            {
                var desktopUrl = $"whatsapp://send?phone={cleanPhone}&text={escapedMsg}";
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = desktopUrl, UseShellExecute = true });
                launchedDesktop = true;
            }
            catch (Exception)
            {
                var webUrl = $"https://web.whatsapp.com/send?phone={cleanPhone}&text={escapedMsg}";
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = webUrl, UseShellExecute = true });
            }

            // 6. Automated pasting and attachment send
            _ = Task.Run(async () =>
            {
                // Wait for WhatsApp to open and load the chat window
                await Task.Delay(4000);

                try
                {
                    var processes = System.Diagnostics.Process.GetProcessesByName("WhatsApp");
                    if (processes.Length > 0)
                    {
                        var handle = processes[0].MainWindowHandle;
                        if (handle != IntPtr.Zero)
                        {
                            SetForegroundWindow(handle);
                        }
                    }
                }
                catch { }

                // Simulate Ctrl+V to paste the PDF
                SimulateCtrlV();

                // Wait for WhatsApp to render the attachment preview screen
                await Task.Delay(1500);

                // Simulate Enter key to send the attachment
                SimulateEnter();
            });
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to share on WhatsApp");
            MessageBox.Show($"Failed to initiate WhatsApp share: {ex.Message}", "WhatsApp Share Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // Merged Financial Summary Fields & Properties
    [ObservableProperty] private DateTime _financialStartDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
    [ObservableProperty] private DateTime _financialEndDate = DateTime.Today;
    [ObservableProperty] private bool _isFinancialLoading;

    [ObservableProperty] private double _totalBankCash;
    [ObservableProperty] private double _totalCashInHand;
    [ObservableProperty] private double _totalDigitalPayments;
    [ObservableProperty] private double _totalExpenses;
    [ObservableProperty] private double _totalCreditorRepayments;
    [ObservableProperty] private double _totalDebitorsOutstanding;
    [ObservableProperty] private double _netCashPosition;
    [ObservableProperty] private double _overallOutstandingBalance;
    [ObservableProperty] private int _activeDebtorsCount;

    public ObservableCollection<CreditorRepayment> Repayments { get; } = new();
    public ObservableCollection<DebtorLogEntryDto> DebtorLogs { get; } = new();

    partial void OnFinancialStartDateChanged(DateTime value) => _ = LoadFinancialsAsync();
    partial void OnFinancialEndDateChanged(DateTime value) => _ = LoadFinancialsAsync();

    partial void OnSelectedTabIndexChanged(int value)
    {
        if (value == 2) // Financial Summary tab
        {
            _ = LoadFinancialsAsync();
        }
    }

    [RelayCommand]
    public async Task LoadFinancialsAsync()
    {
        IsFinancialLoading = true;
        try
        {
            var entriesResult = await _dsmRepo.GetEntriesForDateRangeAsync(FinancialStartDate, FinancialEndDate);
            var entries = entriesResult.Success && entriesResult.Data != null ? entriesResult.Data : new List<DsmEntry>();

            var shiftRepo = App.Services.GetRequiredService<IShiftRepository>();
            var shiftsResult = await shiftRepo.GetShiftsByDateRangeAsync(FinancialStartDate, FinancialEndDate);
            var shifts = shiftsResult.Success && shiftsResult.Data != null ? shiftsResult.Data : new List<Shift>();
            var shiftIds = shifts.Select(s => s.ShiftId).ToList();

            TotalBankCash = 0; TotalCashInHand = 0; TotalDigitalPayments = 0; TotalExpenses = 0;
            TotalDebitorsOutstanding = 0;
            DebtorLogs.Clear();

            foreach (var entry in entries)
            {
                TotalBankCash += entry.CashDenominations.Where(x => x.CashType == "Cash1").Sum(x => x.TotalAmount)
                                 + (entry.PaymentCollection?.CashDeposit ?? 0);
                TotalCashInHand += entry.CashDenominations.Where(x => x.CashType == "Cash2").Sum(x => x.TotalAmount);

                TotalDigitalPayments += (entry.PaymentCollection?.PhonePe ?? 0)
                                        + (entry.PaymentCollection?.PhonePeCardMorning ?? 0)
                                        + (entry.PaymentCollection?.PhonePeCardNight ?? 0)
                                        + (entry.PaymentCollection?.CreditCard ?? 0)
                                        + (entry.PaymentCollection?.PetroCard ?? 0)
                                        + (entry.PaymentCollection?.DynamicItemsTotal ?? 0);

                TotalExpenses += entry.Expenses.Sum(e => e.Amount);
                var shiftDebits = entry.DebitEntries.Where(d => !DebitEntry.IsChequeBounceCharge(d)).ToList();
                TotalDebitorsOutstanding += shiftDebits.Sum(d => d.Amount);

                foreach (var d in shiftDebits)
                {
                    DebtorLogs.Add(new DebtorLogEntryDto
                    {
                        Date = entry.Shift?.ShiftDate ?? entry.CreatedAt,
                        DsmName = entry.DsmName,
                        DebtorName = d.DebtorName,
                        ChequeNo = d.ChequeNo,
                        Amount = d.Amount
                    });
                }
            }

            var expenseRepo = App.Services.GetRequiredService<IExpenseRepository>();
            var shiftExpResult = await expenseRepo.GetExpensesByShiftIdsAsync(shiftIds);
            if (shiftExpResult.Success && shiftExpResult.Data != null)
                TotalExpenses += shiftExpResult.Data.Sum(e => e.Amount);

            var repResult = await _repaymentRepo.GetByDateRangeAsync(FinancialStartDate, FinancialEndDate);
            Repayments.Clear();
            if (repResult.Success && repResult.Data != null)
            {
                TotalCreditorRepayments = (double)repResult.Data.Sum(r => r.Amount);
                foreach (var r in repResult.Data)
                    Repayments.Add(r);
            }

            NetCashPosition = TotalBankCash + TotalCashInHand + TotalDigitalPayments - TotalExpenses;

            var creditorRepo = App.Services.GetRequiredService<ICreditorRepository>();
            var creditorsRes = await creditorRepo.GetAllActiveAsync();
            var creditors = creditorsRes.Success ? creditorsRes.Data ?? new List<Creditor>() : new List<Creditor>();

            var allEntriesResult = await _dsmRepo.GetEntriesForDateRangeAsync(new DateTime(2000, 1, 1), DateTime.Today.AddYears(5));
            var allDebits = allEntriesResult.Success && allEntriesResult.Data != null
                ? allEntriesResult.Data.SelectMany(e => e.DebitEntries).Where(d => !string.IsNullOrWhiteSpace(d.DebtorName)).ToList()
                : new List<DebitEntry>();

            var debitsGrouped = allDebits
                .GroupBy(d => d.DebtorName.Trim().ToLower())
                .ToDictionary(g => g.Key, g => g.Sum(d => d.Amount));

            var repaymentsResult = await _repaymentRepo.GetByDateRangeAsync(new DateTime(2000, 1, 1), DateTime.Today.AddYears(5));
            var allRepayments = repaymentsResult.Success && repaymentsResult.Data != null
                ? repaymentsResult.Data.Where(r => !string.IsNullOrWhiteSpace(r.CreditorName)
                    && !r.CreditorName.Contains("DSM Loss", StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<CreditorRepayment>();

            var repaymentsGrouped = allRepayments
                .GroupBy(r => r.CreditorName.Trim().ToLower())
                .ToDictionary(g => g.Key, g => g.Sum(r => r.Amount));

            using var summaryCtx = _services.GetRequiredService<FuelProDbContext>();
            var openingLookup = await LoadDebtorOpeningBalanceLookupAsync(summaryCtx);

            double overallOutstanding = 0;
            int activeCount = 0;
            foreach (var c in creditors)
            {
                var key = c.Name.Trim().ToLower();
                debitsGrouped.TryGetValue(key, out var totalDebt);
                repaymentsGrouped.TryGetValue(key, out var totalRepayment);
                double openingBal = openingLookup.Resolve(c.CreditorId, c.Name);
                var balance = openingBal + totalDebt - totalRepayment;
                if (balance > 0.01)
                {
                    overallOutstanding += balance;
                    activeCount++;
                }
            }

            OverallOutstandingBalance = overallOutstanding;
            ActiveDebtorsCount = activeCount;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load financial summary in merged view");
        }
        finally { IsFinancialLoading = false; }
    }

    private static async Task<DebtorOpeningBalanceLookup> LoadDebtorOpeningBalanceLookupAsync(FuelProDbContext context)
    {
        var allOpeningBalances = await context.OpeningBalances
            .AsNoTracking()
            .Where(o => o.EntityType == "Debtor" && o.IsActive)
            .ToListAsync();
        return new DebtorOpeningBalanceLookup(allOpeningBalances);
    }

    internal sealed class DebtorOpeningBalanceLookup
    {
        private readonly Dictionary<int, double> _byCreditorId = new();
        private readonly Dictionary<int, double> _legacyUnlinkedByIdentifierId = new();
        private readonly Dictionary<string, double> _byName = new(StringComparer.OrdinalIgnoreCase);

        public DebtorOpeningBalanceLookup(IEnumerable<OpeningBalance> activeDebtorOpeningBalances)
        {
            foreach (var ob in activeDebtorOpeningBalances)
            {
                if (ob.CreditorId.HasValue)
                {
                    // Explicit CreditorId owns this record exclusively; never also bind by raw EntityIdentifier.
                    _byCreditorId[ob.CreditorId.Value] = ob.Amount;
                }
                else if (int.TryParse(ob.EntityIdentifier?.Trim(), out var cid))
                {
                    _legacyUnlinkedByIdentifierId[cid] = ob.Amount;
                }
                else if (!string.IsNullOrWhiteSpace(ob.EntityIdentifier))
                {
                    _byName[ob.EntityIdentifier.Trim()] = ob.Amount;
                }
            }
        }

        public double Resolve(int? creditorId, string debtorName)
        {
            if (creditorId.HasValue)
            {
                if (_byCreditorId.TryGetValue(creditorId.Value, out var obAmount))
                    return obAmount;

                if (_legacyUnlinkedByIdentifierId.TryGetValue(creditorId.Value, out var legacyAmount))
                    return legacyAmount;
            }

            if (!string.IsNullOrWhiteSpace(debtorName) &&
                _byName.TryGetValue(debtorName.Trim(), out var obByNameAmount))
            {
                return obByNameAmount;
            }

            return 0.0;
        }
    }

    [RelayCommand]
    private void PrintFinancialSummary()
    {
        try
        {
            var summaryCards = new List<GenericGridPrintCard>
            {
                new() { Label = "Net Cash Position", Value = "₹" + NetCashPosition.ToString("N2"), Highlight = true },
                new() { Label = "Bank Cash", Value = "₹" + TotalBankCash.ToString("N2"), Highlight = false },
                new() { Label = "Cash In Hand", Value = "₹" + TotalCashInHand.ToString("N2"), Highlight = false },
                new() { Label = "Digital Collections", Value = "₹" + TotalDigitalPayments.ToString("N2"), Highlight = false },
                new() { Label = "Total Expenses", Value = "₹" + TotalExpenses.ToString("N2"), Highlight = false },
                new() { Label = "Debtor Repayments", Value = "₹" + TotalCreditorRepayments.ToString("N2"), Highlight = false },
                new() { Label = "Debtor Debits", Value = "₹" + TotalDebitorsOutstanding.ToString("N2"), Highlight = false },
                new() { Label = "Overall Outstanding", Value = "₹" + OverallOutstandingBalance.ToString("N2"), Highlight = false },
                new() { Label = "Overall Active Debtors", Value = ActiveDebtorsCount.ToString(), Highlight = false }
            };

            var headers = new List<string> { "Date", "Type / Mode", "Debtor Name", "Cheque No / Details", "Debit (Sales on Credit)", "Credit (Repayments Received)" };
            var rows = new List<List<string>>();

            foreach (var d in DebtorLogs)
            {
                rows.Add(new List<string>
                {
                    d.Date.ToString("dd-MMM-yyyy"),
                    "Debtor Debit",
                    d.DebtorName,
                    d.ChequeNo ?? "—",
                    "₹" + d.Amount.ToString("N2"),
                    "—"
                });
            }

            foreach (var r in Repayments)
            {
                rows.Add(new List<string>
                {
                    r.RepaymentDate.ToString("dd-MMM-yyyy"),
                    $"Repayment ({r.PaymentMode})",
                    r.CreditorName,
                    r.ChequeNo ?? "—",
                    "—",
                    "₹" + r.Amount.ToString("N2")
                });
            }

            rows = rows.OrderBy(r => DateTime.ParseExact(r[0], "dd-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture)).ToList();

            var printData = new GenericGridPrintData
            {
                Title = "Financial Summary Statement",
                Subtitle = $"Date Range: {FinancialStartDate:dd-MMM-yyyy} to {FinancialEndDate:dd-MMM-yyyy}",
                SummaryCards = summaryCards,
                Headers = headers,
                Rows = rows,
                ShowSignatures = true
            };

            _printService.PrintGenericGrid(printData);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to print Financial Summary report");
            MessageBox.Show($"Print failed: {ex.Message}", "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task ExportFinancialSummaryExcelAsync()
    {
        try
        {
            var summaryCards = new List<GenericGridPrintCard>
            {
                new() { Label = "Net Cash Position", Value = "₹" + NetCashPosition.ToString("N2"), Highlight = true },
                new() { Label = "Bank Cash", Value = "₹" + TotalBankCash.ToString("N2"), Highlight = false },
                new() { Label = "Cash In Hand", Value = "₹" + TotalCashInHand.ToString("N2"), Highlight = false },
                new() { Label = "Digital Collections", Value = "₹" + TotalDigitalPayments.ToString("N2"), Highlight = false },
                new() { Label = "Total Expenses", Value = "₹" + TotalExpenses.ToString("N2"), Highlight = false },
                new() { Label = "Debtor Repayments", Value = "₹" + TotalCreditorRepayments.ToString("N2"), Highlight = false },
                new() { Label = "Debtor Debits", Value = "₹" + TotalDebitorsOutstanding.ToString("N2"), Highlight = false },
                new() { Label = "Overall Outstanding", Value = "₹" + OverallOutstandingBalance.ToString("N2"), Highlight = false },
                new() { Label = "Overall Active Debtors", Value = ActiveDebtorsCount.ToString(), Highlight = false }
            };

            var headers = new List<string> { "Date", "Type / Mode", "Debtor Name", "Cheque No / Details", "Debit (Sales on Credit)", "Credit (Repayments Received)" };
            var rows = new List<List<string>>();

            foreach (var d in DebtorLogs)
            {
                rows.Add(new List<string>
                {
                    d.Date.ToString("dd-MMM-yyyy"),
                    "Debtor Debit",
                    d.DebtorName,
                    d.ChequeNo ?? "—",
                    "₹" + d.Amount.ToString("N2"),
                    "—"
                });
            }

            foreach (var r in Repayments)
            {
                rows.Add(new List<string>
                {
                    r.RepaymentDate.ToString("dd-MMM-yyyy"),
                    $"Repayment ({r.PaymentMode})",
                    r.CreditorName,
                    r.ChequeNo ?? "—",
                    "—",
                    "₹" + r.Amount.ToString("N2")
                });
            }

            rows = rows.OrderBy(r => DateTime.ParseExact(r[0], "dd-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture)).ToList();

            var printData = new GenericGridPrintData
            {
                Title = "Financial Summary Statement",
                Subtitle = $"Date Range: {FinancialStartDate:dd-MMM-yyyy} to {FinancialEndDate:dd-MMM-yyyy}",
                SummaryCards = summaryCards,
                Headers = headers,
                Rows = rows,
                ShowSignatures = true
            };

            var path = await _excelExportService.ExportGenericGridAsync(printData, "FinancialSummary");
            MessageBox.Show($"Report exported successfully to:\n{path}", "Export Success", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to export Financial Summary to Excel");
            MessageBox.Show($"Export failed: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // --- DSM Personal Debtors Section ---
    [ObservableProperty] private ObservableCollection<DsmPersonalDebtorSummaryRow> _dsmPersonalDebtorsSummary = new();
    [ObservableProperty] private DsmPersonalDebtorSummaryRow? _selectedDsmPersonalDebtorSummary;

    [ObservableProperty] private ObservableCollection<DsmPersonalDebtor> _selectedDsmPersonalDebtorEntries = new();
    [ObservableProperty] private DsmPersonalDebtor? _selectedDsmPersonalDebtorEntry;

    [ObservableProperty] private double _personalRepaymentAmount;
    [ObservableProperty] private string _personalRepaymentPaymentMethod = "Cash";
    [ObservableProperty] private DateTime _personalRepaymentDate = DateTime.Today;
    [ObservableProperty] private string _personalRepaymentRemarks = "";

    partial void OnSelectedDsmPersonalDebtorSummaryChanged(DsmPersonalDebtorSummaryRow? value)
    {
        _ = LoadSelectedDsmPersonalDebtorEntriesAsync();
    }

    public async Task LoadDsmPersonalDebtorsAsync()
    {
        try
        {
            var debtorsList = await _dbContext.DsmPersonalDebtors.ToListAsync();
            var repaymentsList = await _dbContext.DsmPersonalDebtorRepayments.ToListAsync();

            var summary = debtorsList
                .GroupBy(d => d.DsmName, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var dsmName = g.Key;
                    var totalBorrowed = g.Where(d => d.EntryType == "Operational").Sum(d => d.Amount);
                    var openingBalance = g.Where(d => d.EntryType == "OpeningBalance").Sum(d => d.Amount);
                    var personalDebtorIds = g.Where(d => d.EntryType != "DeactivatedOpening").Select(d => d.Id).ToList();
                    var totalRepaid = repaymentsList
                        .Where(r => personalDebtorIds.Contains(r.DsmPersonalDebtorId))
                        .Sum(r => r.Amount);

                    return new DsmPersonalDebtorSummaryRow
                    {
                        DsmName = dsmName,
                        OpeningBalance = openingBalance,
                        TotalBorrowed = totalBorrowed,
                        TotalRepaid = totalRepaid
                    };
                })
                .Where(s => Math.Abs(s.Balance) > 0.001 || s.OpeningBalance > 0 || s.TotalBorrowed > 0 || s.TotalRepaid > 0)
                .OrderBy(s => s.DsmName)
                .ToList();

            DsmPersonalDebtorsSummary.Clear();
            foreach (var s in summary)
            {
                DsmPersonalDebtorsSummary.Add(s);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load DSM personal debtors summary");
        }
    }

    public async Task LoadSelectedDsmPersonalDebtorEntriesAsync()
    {
        SelectedDsmPersonalDebtorEntries.Clear();
        SelectedDsmPersonalDebtorEntry = null;
        PersonalRepaymentAmount = 0;
        PersonalRepaymentRemarks = "";

        if (SelectedDsmPersonalDebtorSummary == null) return;

        try
        {
            var name = SelectedDsmPersonalDebtorSummary.DsmName;
            var entries = await _dbContext.DsmPersonalDebtors
                .Where(d => d.DsmName == name && d.EntryType != "DeactivatedOpening")
                .OrderByDescending(d => d.Date)
                .ToListAsync();

            var repayments = await _dbContext.DsmPersonalDebtorRepayments.ToListAsync();

            foreach (var e in entries)
            {
                e.RepaidAmount = repayments
                    .Where(r => r.DsmPersonalDebtorId == e.Id)
                    .Sum(r => r.Amount);

                SelectedDsmPersonalDebtorEntries.Add(e);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to load DSM personal debtor entries for selection");
        }
    }

    [RelayCommand]
    private async Task ToggleSalaryDeductionAsync(DsmPersonalDebtor debtor)
    {
        if (debtor == null) return;
        try
        {
            var dbEntry = await _dbContext.DsmPersonalDebtors.FindAsync(debtor.Id);
            if (dbEntry != null)
            {
                dbEntry.DeductFromSalary = debtor.DeductFromSalary;
                await _dbContext.SaveChangesAsync();
                
                // Let's force sync
                var syncEngine = App.Services.GetRequiredService<FuelPro.Sync.SyncEngine>();
                _ = syncEngine.ForceSyncAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to toggle salary deduction");
            MessageBox.Show($"Error toggling salary deduction: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task SavePersonalRepaymentAsync()
    {
        if (SelectedDsmPersonalDebtorEntry == null)
        {
            MessageBox.Show("Please select a personal debtor entry to repay.", "Selection Required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (PersonalRepaymentAmount <= 0)
        {
            MessageBox.Show("Please enter a valid repayment amount.", "Invalid Amount", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            SelectedDsmPersonalDebtorEntry.RepaidAmount += PersonalRepaymentAmount;
            _dbContext.DsmPersonalDebtors.Update(SelectedDsmPersonalDebtorEntry);

            var repayment = new DsmPersonalDebtorRepayment
            {
                DsmPersonalDebtorId = SelectedDsmPersonalDebtorEntry.Id,
                Amount = PersonalRepaymentAmount,
                Date = PersonalRepaymentDate,
                PaymentMethod = PersonalRepaymentPaymentMethod,
                Source = "OwnerPayroll",
                Denom500 = 0,
                Denom200 = 0,
                Denom100 = 0,
                Denom50 = 0,
                Denom20 = 0,
                Denom10 = 0,
                Coins = 0
            };

            _dbContext.DsmPersonalDebtorRepayments.Add(repayment);
            await _dbContext.SaveChangesAsync();

            MessageBox.Show("Repayment recorded successfully.", "Success", MessageBoxButton.OK, MessageBoxImage.Information);

            // Reload data
            await LoadSelectedDsmPersonalDebtorEntriesAsync();
            await LoadDsmPersonalDebtorsAsync();

            var syncEngine = App.Services.GetRequiredService<FuelPro.Sync.SyncEngine>();
            _ = syncEngine.ForceSyncAsync();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save personal debtor repayment");
            MessageBox.Show($"Error saving repayment: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, int dwExtraInfo);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const byte VK_CONTROL = 0x11;
    private const byte VK_V = 0x56;
    private const byte VK_RETURN = 0x0D;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private static void SimulateCtrlV()
    {
        keybd_event(VK_CONTROL, 0, 0, 0);
        keybd_event(VK_V, 0, 0, 0);
        keybd_event(VK_V, 0, KEYEVENTF_KEYUP, 0);
        keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, 0);
    }

    private static void SimulateEnter()
    {
        keybd_event(VK_RETURN, 0, 0, 0);
        keybd_event(VK_RETURN, 0, KEYEVENTF_KEYUP, 0);
    }
}

public class DsmPersonalDebtorSummaryRow
{
    public string DsmName { get; set; } = string.Empty;
    public double OpeningBalance { get; set; }
    public double TotalBorrowed { get; set; }
    public double TotalRepaid { get; set; }
    public double Balance => OpeningBalance + TotalBorrowed - TotalRepaid;
}

