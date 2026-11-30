using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuelPro.Core.Models;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Services;
using FuelPro.UI.Printing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace FuelPro.UI.ViewModels;

public partial class OilDefDailyLogViewModel : ObservableObject
{
    private readonly FuelProDbContext _dbContext;
    private readonly IFinancialCalculationService _financialCalcService;
    private readonly IShiftRepository _shiftRepository;
    private readonly IShiftCycleService _shiftCycleService;
    private readonly AuthService? _authService;
    private readonly IOilDefManagementService _managementService;
    private readonly ISyncSaveCoordinator? _syncSaveCoordinator;

    public bool CanManageOilDef => _authService?.CanManageOilDef ?? false;
    public bool IsReadOnlyMode => !CanManageOilDef;
    private readonly PrintService _printService;
    private readonly System.Threading.SemaphoreSlim _dbLock = new(1, 1);
    private bool _isApplyingPreset;
    private bool _isApplyingEdit;

    [ObservableProperty] private DateTime _startDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
    [ObservableProperty] private DateTime _endDate = DateTime.Today;
    [ObservableProperty] private string _selectedPreset = "Monthly";
    [ObservableProperty] private bool _isLoading;

    // Oil Summary
    [ObservableProperty] private double _oilOpening;
    [ObservableProperty] private double _oilPurchasedQty;
    [ObservableProperty] private double _oilSoldQty;
    [ObservableProperty] private double _oilClosing;
    [ObservableProperty] private double _oilPurchaseValue;
    [ObservableProperty] private double _oilSalesValue;
    [ObservableProperty] private double _oilGrossProfit;
    [ObservableProperty] private double _oilNetProfit;

    // DEF Summary
    [ObservableProperty] private double _defOpening;
    [ObservableProperty] private double _defPurchasedQty;
    [ObservableProperty] private double _defSoldQty;
    [ObservableProperty] private double _defClosing;
    [ObservableProperty] private double _defPurchaseValue;
    [ObservableProperty] private double _defSalesValue;
    [ObservableProperty] private double _defGrossProfit;
    [ObservableProperty] private double _defNetProfit;

    // Combined Summary
    [ObservableProperty] private double _totalOilSales;
    [ObservableProperty] private double _totalDefSales;
    [ObservableProperty] private double _totalOilProfit;
    [ObservableProperty] private double _totalDefProfit;

    // Active Product Catalog
    public ObservableCollection<ProductMaster> ActiveProducts { get; } = new();
    [ObservableProperty] private ProductMaster? _selectedProduct;
    [ObservableProperty] private ProductMaster? _selectedProductForPurchase;

    // Record Sales Form
    [ObservableProperty] private DateTime _saleDate = DateTime.Today;
    [ObservableProperty] private Shift? _selectedSaleShift;
    [ObservableProperty] private double _saleQty;
    [ObservableProperty] private double _saleRate;

    public ObservableCollection<Shift> SaleShifts { get; } = new();

    // Add Purchases Form
    [ObservableProperty] private DateTime _purchaseDate = DateTime.Today;
    [ObservableProperty] private string _purchaseSupplierName = string.Empty;
    [ObservableProperty] private string _purchaseInvoiceNumber = string.Empty;
    [ObservableProperty] private double _purchaseQty;
    [ObservableProperty] private double _purchaseUnitPrice;

    // Stock Adjustments Form
    [ObservableProperty] private DateTime _adjustmentDate = DateTime.Today;
    [ObservableProperty] private double _adjustmentQty;
    [ObservableProperty] private string _selectedAdjustmentType = "Physical Count Correction";
    [ObservableProperty] private string _adjustmentRemarks = string.Empty;

    public ObservableCollection<string> AdjustmentTypes { get; } = new()
    {
        "Physical Count Correction",
        "Damaged Stock",
        "Expired Item",
        "Supplier Return",
        "Opening Balance Correction"
    };

    // Product Catalog Entry Form
    [ObservableProperty] private string _newProductName = string.Empty;
    [ObservableProperty] private string _newProductCategory = "Oil"; // "Oil" or "DEF"
    [ObservableProperty] private string _newProductUnit = "Litre"; // "Litre", "Bottle", "Piece"
    [ObservableProperty] private double _newProductDefaultSaleRate;

    public ObservableCollection<string> ProductCategories { get; } = new() { "Oil", "DEF" };
    public ObservableCollection<string> ProductUnits { get; } = new() { "Litre", "Bottle", "Piece" };

    // Grids History Lists
    public ObservableCollection<OilDefDailyLog> HistoryLogs { get; } = new();
    public ObservableCollection<OilDefDailyLog> HistoryAdjustments { get; } = new();
    public ObservableCollection<OilDefPurchase> HistoryPurchases { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingPurchase))]
    private OilDefPurchase? _editingPurchase;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingSale))]
    private OilDefDailyLog? _editingSaleLog;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingAdjustment))]
    private OilDefDailyLog? _editingAdjustmentLog;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingProduct))]
    [NotifyPropertyChangedFor(nameof(ProductFormTitle))]
    [NotifyPropertyChangedFor(nameof(ProductButtonContent))]
    private ProductMaster? _editingProduct;

    public bool IsEditingPurchase => EditingPurchase != null;
    public bool IsEditingSale => EditingSaleLog != null;
    public bool IsEditingAdjustment => EditingAdjustmentLog != null;
    public bool IsEditingProduct => EditingProduct != null;
    public string ProductFormTitle => IsEditingProduct ? "Edit Product" : "Add Product to Catalog";
    public string ProductButtonContent => IsEditingProduct ? "Update Product" : "Add to Catalog";

    public OilDefDailyLogViewModel(
        FuelProDbContext dbContext,
        IFinancialCalculationService financialCalcService,
        IShiftRepository shiftRepository,
        IShiftCycleService shiftCycleService,
        AuthService? authService = null,
        IOilDefManagementService? managementService = null,
        bool autoInit = true,
        ISyncSaveCoordinator? syncSaveCoordinator = null)
    {
        _dbContext = dbContext;
        _financialCalcService = financialCalcService;
        _shiftRepository = shiftRepository;
        _shiftCycleService = shiftCycleService;
        _authService = authService;
        _managementService = managementService ?? new OilDefManagementService(_authService);
        _syncSaveCoordinator = syncSaveCoordinator ?? App.Services?.GetService<ISyncSaveCoordinator>();
        _printService = new PrintService();

        if (autoInit)
        {
            _ = InitAsync();
        }
    }

    private async Task<IAsyncDisposable?> TryBeginSaveScopeAsync()
    {
        var coordinator = _syncSaveCoordinator ?? App.Services?.GetService<ISyncSaveCoordinator>();
        return coordinator != null ? await coordinator.BeginSaveScopeAsync() : null;
    }

    private async Task InitAsync()
    {
        await LoadProductsAsync();
        await LoadSaleShiftsAsync();
        await SetPresetAsync(SelectedPreset);
    }

    partial void OnSaleDateChanged(DateTime value)
    {
        if (_isApplyingEdit) return;
        _ = LoadSaleShiftsAsync();
    }

    [RelayCommand]
    public async Task LoadSaleShiftsAsync()
    {
        await LoadSaleShiftsInternalAsync(SelectedSaleShift?.ShiftId);
    }

    public async Task LoadSaleShiftsInternalAsync(int? preferredShiftId)
    {
        try
        {
            var selectedShiftId = preferredShiftId ?? SelectedSaleShift?.ShiftId;
            var targetDate = SaleDate.Date;
            var shiftTypes = _shiftCycleService.GetShiftsForDate(targetDate);

            // 1. Inspect physical records for target date in DB to detect any data integrity anomalies
            var existingShiftsForDate = await _dbContext.Shifts
                .Where(s => s.ShiftDate == targetDate)
                .ToListAsync();

            var duplicateGroups = existingShiftsForDate
                .GroupBy(s => _shiftCycleService.NormalizeShiftType(s.ShiftType))
                .Where(g => !string.IsNullOrEmpty(g.Key) && g.Count() > 1)
                .ToList();

            if (duplicateGroups.Any())
            {
                foreach (var group in duplicateGroups)
                {
                    var shiftIds = string.Join(", ", group.Select(s => s.ShiftId));
                    Serilog.Log.Warning(
                        "[Data Integrity Warning] Multiple physical Shift records detected for date {Date} and shift slot '{Slot}': ShiftIds [{ShiftIds}]. Preserving records in database without deletion/merging.",
                        targetDate.ToString("yyyy-MM-dd"), group.Key, shiftIds);
                }
            }

            // 2. Identify preferred shift if provided and belongs to target date
            Shift? preferredShift = null;
            if (selectedShiftId.HasValue)
            {
                preferredShift = existingShiftsForDate.FirstOrDefault(s => s.ShiftId == selectedShiftId.Value)
                    ?? await _dbContext.Shifts.FindAsync(selectedShiftId.Value);

                if (preferredShift != null && preferredShift.ShiftDate.Date != targetDate)
                {
                    // Preferred shift belongs to a different date; do not select or place it into today's slot
                    preferredShift = null;
                    selectedShiftId = null;
                }
            }

            // 3. Guarantee exactly one valid option per operational shift slot (A, B, C)
            var loadedShifts = new List<Shift>();
            foreach (var shiftType in shiftTypes)
            {
                var normSlot = _shiftCycleService.NormalizeShiftType(shiftType);

                // If editing an existing sale referencing an alternate record for this slot, preserve that record's identity
                if (preferredShift != null && _shiftCycleService.NormalizeShiftType(preferredShift.ShiftType) == normSlot)
                {
                    loadedShifts.Add(preferredShift);
                    continue;
                }

                // Otherwise, use existing matching record if already present in DB
                var matchingExisting = existingShiftsForDate.FirstOrDefault(s => _shiftCycleService.NormalizeShiftType(s.ShiftType) == normSlot);
                if (matchingExisting != null)
                {
                    loadedShifts.Add(matchingExisting);
                    continue;
                }

                // If not present in DB, get or create canonical shift
                var result = await _shiftRepository.GetOrCreateShiftAsync(targetDate, shiftType);
                if (result.Success && result.Data != null)
                {
                    loadedShifts.Add(result.Data);
                }
            }

            // Handle any non-standard preferred shift slot that is not in standard cycle shifts
            if (preferredShift != null && !loadedShifts.Any(s => s.ShiftId == preferredShift.ShiftId))
            {
                var prefNorm = _shiftCycleService.NormalizeShiftType(preferredShift.ShiftType);
                if (!loadedShifts.Any(s => _shiftCycleService.NormalizeShiftType(s.ShiftType) == prefNorm))
                {
                    loadedShifts.Add(preferredShift);
                }
            }

            SaleShifts.Clear();
            foreach (var shift in loadedShifts)
                SaleShifts.Add(shift);

            SelectedSaleShift = selectedShiftId.HasValue
                ? SaleShifts.FirstOrDefault(s => s.ShiftId == selectedShiftId.Value)
                : null;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to load shifts for oil/DEF sale date {SaleDate}", SaleDate);
            SaleShifts.Clear();
            SelectedSaleShift = null;
        }
    }

    [RelayCommand]
    public async Task LoadProductsAsync()
    {
        try
        {
            var products = await _dbContext.ProductMasters
                .Where(p => p.IsActive)
                .OrderBy(p => p.ProductName)
                .ToListAsync();

            // Distinct by ProductName in case of any lingering duplicate rows
            var distinctProducts = products
                .GroupBy(p => p.ProductName.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            var currentMonth = DateTime.Today;
            foreach (var p in distinctProducts)
            {
                var latestLog = await _dbContext.OilDefDailyLogs
                    .Where(l => l.ProductId == p.Id)
                    .OrderByDescending(l => l.LogDate)
                    .ThenByDescending(l => l.Id)
                    .FirstOrDefaultAsync();

                if (latestLog != null)
                {
                    p.CurrentStock = Math.Round(latestLog.RemainingStock, 2);
                }
                else
                {
                    var inv = await _dbContext.OilDefInventories
                        .Where(i => i.ProductId == p.Id && i.Year == currentMonth.Year && i.Month == currentMonth.Month)
                        .FirstOrDefaultAsync();
                    p.CurrentStock = Math.Round(inv?.OpeningStock ?? 0.0, 2);
                }
            }

            var prevSelectedId = SelectedProduct?.Id;
            var prevPurchaseSelectedId = SelectedProductForPurchase?.Id;

            ActiveProducts.Clear();
            foreach (var p in distinctProducts) ActiveProducts.Add(p);

            SelectedProduct = ActiveProducts.FirstOrDefault(p => p.Id == prevSelectedId) ?? ActiveProducts.FirstOrDefault();
            SelectedProductForPurchase = ActiveProducts.FirstOrDefault(p => p.Id == prevPurchaseSelectedId) ?? ActiveProducts.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to load active products");
        }
    }

    /// <summary>
    /// Persists the DefaultSaleRate values from the top rate card back to ProductMaster.
    /// Called when manager clicks "Save Rates".
    /// </summary>
    private static void ShowUiMessage(string message, string caption, MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.Information)
    {
        if (Environment.GetEnvironmentVariable("FUELPRO_ENV") != "TEST" && Application.Current != null)
        {
            MessageBox.Show(message, caption, button, image);
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task SaveProductRatesAsync()
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Save Oil & DEF product rates");
        try
        {
            foreach (var product in ActiveProducts)
            {
                var tracked = await _dbContext.ProductMasters.FindAsync(product.Id);
                if (tracked != null)
                {
                    tracked.DefaultSaleRate = product.DefaultSaleRate;
                    _dbContext.Entry(tracked).State = EntityState.Modified;
                }
            }
            await _dbContext.SaveChangesAsync();
            ShowUiMessage("Sale rates saved successfully.", "PyroSync — Rates Updated", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to save product rates");
            ShowUiMessage($"Error saving rates: {ex.Message}", "PyroSync — Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    public async Task SetPresetAsync(string preset)
    {
        _isApplyingPreset = true;
        try
        {
            SelectedPreset = preset;
            switch (preset)
            {
                case "Today":
                    StartDate = DateTime.Today;
                    EndDate = DateTime.Today;
                    break;
                case "Yesterday":
                    StartDate = DateTime.Today.AddDays(-1);
                    EndDate = DateTime.Today.AddDays(-1);
                    break;
                case "Weekly":
                    StartDate = DateTime.Today.AddDays(-6);
                    EndDate = DateTime.Today;
                    break;
                case "Monthly":
                    StartDate = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
                    EndDate = DateTime.Today;
                    break;
            }
        }
        finally
        {
            _isApplyingPreset = false;
        }
        await LoadDashboardDataAsync();
        await LoadHistoryAsync();
    }

    partial void OnStartDateChanged(DateTime value)
    {
        if (!_isApplyingPreset)
            _ = LoadDashboardDataAsync();
    }

    partial void OnEndDateChanged(DateTime value)
    {
        if (!_isApplyingPreset)
            _ = LoadDashboardDataAsync();
    }
    partial void OnSelectedProductChanged(ProductMaster? value)
    {
        if (value != null)
        {
            SaleRate = value.DefaultSaleRate;
        }
    }

    [RelayCommand]
    public async Task LoadDashboardDataAsync()
    {
        await _dbLock.WaitAsync();
        try
        {
            IsLoading = true;
            var result = await _financialCalcService.CalculateFinancialsAsync(StartDate, EndDate);

            // Oil
            OilOpening = result.OilProfit.OpeningStock;
            OilPurchasedQty = result.OilProfit.PurchasesQuantity;
            OilSoldQty = result.OilProfit.SalesQuantity;
            OilClosing = result.OilProfit.ClosingStock;
            OilPurchaseValue = result.OilProfit.CostOfGoodsSold; // or PurchasesCost
            OilSalesValue = result.OilProfit.SalesRevenue;
            OilGrossProfit = result.OilProfit.TotalProfit;
            OilNetProfit = result.OilProfit.TotalProfit;

            // DEF
            DefOpening = result.DefProfit.OpeningStock;
            DefPurchasedQty = result.DefProfit.PurchasesQuantity;
            DefSoldQty = result.DefProfit.SalesQuantity;
            DefClosing = result.DefProfit.ClosingStock;
            DefPurchaseValue = result.DefProfit.CostOfGoodsSold;
            DefSalesValue = result.DefProfit.SalesRevenue;
            DefGrossProfit = result.DefProfit.TotalProfit;
            DefNetProfit = result.DefProfit.TotalProfit;

            // Combined
            TotalOilSales = OilSalesValue;
            TotalDefSales = DefSalesValue;
            TotalOilProfit = OilGrossProfit;
            TotalDefProfit = DefGrossProfit;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to load dashboard data");
        }
        finally
        {
            IsLoading = false;
            _dbLock.Release();
        }
    }

    [RelayCommand]
    private async Task LoadHistoryAsync()
    {
        await _dbLock.WaitAsync();
        try
        {
            HistoryLogs.Clear();
            var logs = await _dbContext.OilDefDailyLogs
                .Include(l => l.Product)
                .Include(l => l.Shift)
                .Where(l => l.SoldQuantity > 0)
                .OrderByDescending(l => l.LogDate)
                .ThenByDescending(l => l.Id)
                .Take(50)
                .ToListAsync();

            HistoryAdjustments.Clear();
            var adjustments = await _dbContext.OilDefDailyLogs
                .Include(l => l.Product)
                .Include(l => l.Shift)
                .Where(l => l.AdjustmentQuantity != 0)
                .OrderByDescending(l => l.LogDate)
                .ThenByDescending(l => l.Id)
                .Take(50)
                .ToListAsync();

            var productIds = logs.Select(x => x.ProductId)
                .Union(adjustments.Select(x => x.ProductId))
                .Distinct()
                .ToList();

            var allProductLogs = await _dbContext.OilDefDailyLogs
                .Where(l => productIds.Contains(l.ProductId))
                .OrderBy(l => l.LogDate)
                .ThenBy(l => l.Id)
                .ToListAsync();

            // Find the most recent overall log for each product (across all transactions)
            var latestLogPerProduct = allProductLogs
                .GroupBy(x => x.ProductId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.LogDate).ThenByDescending(x => x.Id).First());

            // Track which log is the latest sale/adjustment entry for each product
            var mostRecentSalePerProduct = logs
                .GroupBy(x => x.ProductId)
                .ToDictionary(g => g.Key, g => g.First().Id);

            var mostRecentAdjPerProduct = adjustments
                .GroupBy(x => x.ProductId)
                .ToDictionary(g => g.Key, g => g.First().Id);

            foreach (var l in logs)
            {
                if (l.Product == null && l.ProductId > 0)
                {
                    l.Product = ActiveProducts.FirstOrDefault(p => p.Id == l.ProductId);
                }

                var productLogsOnDate = allProductLogs
                    .Where(x => x.ProductId == l.ProductId && x.LogDate.Date == l.LogDate.Date)
                    .ToList();

                // Most recent sale for this product shows latest available stock and current day's adjustments; older entries preserve historical state
                bool isLatestSale = mostRecentSalePerProduct.TryGetValue(l.ProductId, out var latestSaleId) && latestSaleId == l.Id;
                if (isLatestSale)
                {
                    l.DayAdjustments = productLogsOnDate.Sum(x => x.AdjustmentQuantity);
                    if (latestLogPerProduct.TryGetValue(l.ProductId, out var latestLog))
                    {
                        l.EffectiveStockAfter = latestLog.RemainingStock;
                    }
                    else
                    {
                        l.EffectiveStockAfter = l.RemainingStock;
                    }
                }
                else
                {
                    l.DayAdjustments = 0.0;
                    l.EffectiveStockAfter = l.RemainingStock;
                }

                HistoryLogs.Add(l);
            }

            foreach (var a in adjustments)
            {
                if (a.Product == null && a.ProductId > 0)
                {
                    a.Product = ActiveProducts.FirstOrDefault(p => p.Id == a.ProductId);
                }

                var productLogsOnDate = allProductLogs
                    .Where(x => x.ProductId == a.ProductId && x.LogDate.Date == a.LogDate.Date)
                    .ToList();

                a.DayAdjustments = productLogsOnDate.Sum(x => x.AdjustmentQuantity);

                // Most recent adjustment for this product shows latest available stock; older entries preserve historical stock
                bool isLatestAdj = mostRecentAdjPerProduct.TryGetValue(a.ProductId, out var latestAdjId) && latestAdjId == a.Id;
                if (isLatestAdj && latestLogPerProduct.TryGetValue(a.ProductId, out var latestLog))
                {
                    a.EffectiveStockAfter = latestLog.RemainingStock;
                }
                else
                {
                    a.EffectiveStockAfter = a.RemainingStock;
                }

                HistoryAdjustments.Add(a);
            }

            HistoryPurchases.Clear();
            var purchases = await _dbContext.OilDefPurchases
                .Include(p => p.Product)
                .OrderByDescending(p => p.PurchaseDate)
                .Take(50)
                .ToListAsync();
            foreach (var p in purchases)
            {
                if (p.Product == null && p.ProductId > 0)
                {
                    p.Product = ActiveProducts.FirstOrDefault(x => x.Id == p.ProductId);
                }
                HistoryPurchases.Add(p);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to load history lists");
        }
        finally
        {
            _dbLock.Release();
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private void EditPurchase(OilDefPurchase purchase)
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Edit Oil & DEF purchase");
        if (purchase == null) return;
        EditingPurchase = purchase;
        PurchaseDate = purchase.PurchaseDate;
        SelectedProductForPurchase = ActiveProducts.FirstOrDefault(p => p.Id == purchase.ProductId);
        PurchaseSupplierName = purchase.SupplierName;
        PurchaseInvoiceNumber = purchase.InvoiceNumber;
        PurchaseQty = purchase.Quantity;
        PurchaseUnitPrice = purchase.UnitPrice;
    }

    [RelayCommand]
    private void CancelEditPurchase()
    {
        EditingPurchase = null;
        PurchaseDate = DateTime.Today;
        PurchaseSupplierName = string.Empty;
        PurchaseInvoiceNumber = string.Empty;
        PurchaseQty = 0;
        PurchaseUnitPrice = 0;
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task DeletePurchaseAsync(OilDefPurchase purchase)
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Delete Oil & DEF purchase");
        if (purchase == null) return;

        var prodName = purchase.Product?.ProductName ?? purchase.ProductType;
        var result = MessageBox.Show($"Are you sure you want to delete purchase of {purchase.Quantity:N2} unit(s) for '{prodName}' (Invoice: {purchase.InvoiceNumber}) on {purchase.PurchaseDate:dd-MMM-yyyy}?",
            "Confirm Delete Purchase", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        IsLoading = true;
        try
        {
            await using (await TryBeginSaveScopeAsync())
            {
                var entity = await _dbContext.OilDefPurchases.FindAsync(purchase.Id);
                if (entity != null)
                {
                    var prodId = entity.ProductId;
                    var purchaseDate = entity.PurchaseDate.Date;

                    _dbContext.OilDefPurchases.Remove(entity);
                    await _dbContext.SaveChangesAsync();

                    // Recalculate day's AddedQuantity on OilDefDailyLog
                    var dayPurchasesSum = await _dbContext.OilDefPurchases
                        .Where(p => p.ProductId == prodId && p.PurchaseDate.Date == purchaseDate)
                        .SumAsync(p => p.Quantity);

                    var dailyLog = await _dbContext.OilDefDailyLogs
                        .FirstOrDefaultAsync(l => l.ProductId == prodId && l.LogDate.Date == purchaseDate && l.AddedQuantity > 0);

                    if (dailyLog != null)
                    {
                        dailyLog.AddedQuantity = dayPurchasesSum;
                        if (dailyLog.AddedQuantity == 0 && dailyLog.SoldQuantity == 0 && dailyLog.AdjustmentQuantity == 0)
                        {
                            _dbContext.OilDefDailyLogs.Remove(dailyLog);
                        }
                        else
                        {
                            _dbContext.Entry(dailyLog).State = EntityState.Modified;
                        }
                        await _dbContext.SaveChangesAsync();
                    }

                    await RecalculateRunningBalancesAsync(prodId, purchaseDate);
                }
            }

            if (EditingPurchase?.Id == purchase.Id)
            {
                CancelEditPurchase();
            }

            await LoadDashboardDataAsync();
            await LoadProductsAsync();
            await LoadHistoryAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to delete purchase {PurchaseId}", purchase.Id);
            MessageBox.Show($"Failed to delete purchase: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task EditSaleLogAsync(OilDefDailyLog log)
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Edit Oil & DEF sale");
        if (log == null) return;
        _isApplyingEdit = true;
        try
        {
            EditingSaleLog = log;
            SaleDate = log.LogDate;
            await LoadSaleShiftsInternalAsync(log.ShiftId);
            SelectedProduct = ActiveProducts.FirstOrDefault(p => p.Id == log.ProductId);
            SaleQty = log.SoldQuantity;
            SaleRate = log.EffectiveRate;
        }
        finally
        {
            _isApplyingEdit = false;
        }
    }

    [RelayCommand]
    private void CancelEditSale()
    {
        EditingSaleLog = null;
        SaleDate = DateTime.Today;
        SelectedSaleShift = null;
        SaleQty = 0;
        if (SelectedProduct != null)
        {
            SaleRate = SelectedProduct.DefaultSaleRate;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task DeleteSaleLogAsync(OilDefDailyLog log)
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Delete Oil & DEF sale");
        if (log == null) return;

        var result = System.Windows.MessageBox.Show($"Are you sure you want to delete this sale entry of {log.SoldQuantity} unit(s) for {log.Product?.ProductName ?? log.ProductType}?", "Confirm Delete", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (result != System.Windows.MessageBoxResult.Yes) return;

        try
        {
            await using (await TryBeginSaveScopeAsync())
            {
                var entity = await _dbContext.OilDefDailyLogs.FindAsync(log.Id);
                if (entity != null)
                {
                    var prodId = entity.ProductId;
                    var logDate = entity.LogDate.Date;
                    if (entity.AddedQuantity == 0 && entity.AdjustmentQuantity == 0)
                    {
                        _dbContext.OilDefDailyLogs.Remove(entity);
                    }
                    else
                    {
                        entity.SoldQuantity = 0;
                        entity.OverrideSaleRate = null;
                        _dbContext.Entry(entity).State = EntityState.Modified;
                    }
                    await _dbContext.SaveChangesAsync();
                    await RecalculateRunningBalancesAsync(prodId, logDate);
                }
            }

            if (EditingSaleLog?.Id == log.Id)
            {
                CancelEditSale();
            }

            await LoadDashboardDataAsync();
            await LoadProductsAsync();
            await LoadHistoryAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to delete OilDefDailyLog {LogId}", log.Id);
            System.Windows.MessageBox.Show($"Failed to delete sale log: {ex.Message}", "Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task DeleteAdjustmentLogAsync(OilDefDailyLog log)
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Delete Oil & DEF adjustment");
        if (log == null) return;

        var result = System.Windows.MessageBox.Show($"Are you sure you want to delete this stock adjustment of {log.AdjustmentQuantity} unit(s) for {log.Product?.ProductName ?? log.ProductType}?", "Confirm Delete", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
        if (result != System.Windows.MessageBoxResult.Yes) return;

        try
        {
            await using (await TryBeginSaveScopeAsync())
            {
                var entity = await _dbContext.OilDefDailyLogs.FindAsync(log.Id);
                if (entity != null)
                {
                    var prodId = entity.ProductId;
                    var logDate = entity.LogDate.Date;
                    if (entity.SoldQuantity == 0 && entity.AddedQuantity == 0)
                    {
                        _dbContext.OilDefDailyLogs.Remove(entity);
                    }
                    else
                    {
                        entity.AdjustmentQuantity = 0;
                        entity.AdjustmentType = null;
                        entity.Remarks = null;
                        _dbContext.Entry(entity).State = EntityState.Modified;
                    }
                    await _dbContext.SaveChangesAsync();
                    await RecalculateRunningBalancesAsync(prodId, logDate);
                }
            }

            if (EditingAdjustmentLog?.Id == log.Id)
            {
                CancelEditAdjustment();
            }

            await LoadDashboardDataAsync();
            await LoadProductsAsync();
            await LoadHistoryAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to delete adjustment log {LogId}", log.Id);
            System.Windows.MessageBox.Show($"Failed to delete adjustment log: {ex.Message}", "Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private void EditAdjustmentLog(OilDefDailyLog log)
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Edit Oil & DEF adjustment");
        if (log == null) return;
        EditingAdjustmentLog = log;
        AdjustmentDate = log.LogDate;
        SelectedProduct = ActiveProducts.FirstOrDefault(p => p.Id == log.ProductId);
        AdjustmentQty = log.AdjustmentQuantity;
        SelectedAdjustmentType = log.AdjustmentType ?? "Physical Count Correction";
        AdjustmentRemarks = log.Remarks ?? string.Empty;
    }

    [RelayCommand]
    private void CancelEditAdjustment()
    {
        EditingAdjustmentLog = null;
        AdjustmentDate = DateTime.Today;
        AdjustmentQty = 0;
        SelectedAdjustmentType = "Physical Count Correction";
        AdjustmentRemarks = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task SaveSaleAsync()
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Record Oil & DEF sale");
        if (SelectedProduct == null)
        {
            ShowUiMessage("Please select a product to log sales.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (SaleQty <= 0)
        {
            ShowUiMessage("Sales quantity must be greater than zero.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (EditingSaleLog == null && SelectedSaleShift == null)
        {
            ShowUiMessage("Please select the originating shift for this sale.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (SelectedSaleShift != null && SelectedSaleShift.ShiftDate.Date != SaleDate.Date)
        {
            ShowUiMessage("The selected shift must belong to the sale date.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsLoading = true;
        try
        {
            await using (await TryBeginSaveScopeAsync())
            {
                // If editing, validate same day edit restriction
                if (EditingSaleLog != null)
                {
                    if (EditingSaleLog.LogDate.Date != DateTime.Today)
                    {
                        ShowUiMessage("Mistaken entries can only be edited on the same day.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    var entity = await _dbContext.OilDefDailyLogs.FindAsync(EditingSaleLog.Id);
                    if (entity != null)
                    {
                        var oldProductId = entity.ProductId;
                        var oldDate = entity.LogDate.Date;
                        var newDate = SaleDate.Date;
                        await _managementService.SaveSaleAsync(
                            _dbContext,
                            newDate == DateTime.Today ? DateTime.Now : newDate,
                            SelectedProduct,
                            SaleQty,
                            SaleRate,
                            SelectedSaleShift?.ShiftId,
                            entity);

                        if (oldProductId != SelectedProduct.Id || oldDate != newDate)
                        {
                            await RecalculateRunningBalancesAsync(oldProductId, oldDate);
                        }
                        await RecalculateRunningBalancesAsync(SelectedProduct.Id, newDate);

                        ShowUiMessage("Sale entry updated and stock recalculated successfully!", "PyroSync — Success", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
                else
                {
                    await _managementService.SaveSaleAsync(
                        _dbContext,
                        SaleDate.Date == DateTime.Today ? DateTime.Now : SaleDate.Date,
                        SelectedProduct,
                        SaleQty,
                        SaleRate,
                        SelectedSaleShift!.ShiftId);
                    await RecalculateRunningBalancesAsync(SelectedProduct.Id, SaleDate.Date);

                    ShowUiMessage("Sales logged and stock recalculated successfully!", "PyroSync — Success", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            
            // Reset
            SaleQty = 0;
            SelectedSaleShift = null;
            SaleRate = SelectedProduct.DefaultSaleRate;
            EditingSaleLog = null; // Clear edit state

            await LoadDashboardDataAsync();
            await LoadProductsAsync();
            await LoadHistoryAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to save sale");
            ShowUiMessage($"Error saving sale: {ex.Message}", "PyroSync — Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsLoading = false; }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task SavePurchaseAsync()
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Save Oil & DEF purchase");
        if (SelectedProductForPurchase == null)
        {
            MessageBox.Show("Please select a product.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(PurchaseSupplierName) || string.IsNullOrWhiteSpace(PurchaseInvoiceNumber))
        {
            MessageBox.Show("Supplier Name and Invoice Number are required.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (PurchaseQty <= 0 || PurchaseUnitPrice <= 0)
        {
            MessageBox.Show("Quantity and Unit Price must be greater than zero.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsLoading = true;
        try
        {
            bool savedSuccessfully = false;
            await using (await TryBeginSaveScopeAsync())
            {
                if (EditingPurchase != null)
                {
                    // Validate same-day edit
                    if (EditingPurchase.PurchaseDate.Date != DateTime.Today)
                    {
                        ShowUiMessage("Mistaken entries can only be edited on the same day.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    var oldProductId = EditingPurchase.ProductId;
                    var oldPurchaseDate = EditingPurchase.PurchaseDate.Date;

                    // Load tracked purchase
                    var purchase = await _dbContext.OilDefPurchases.FindAsync(EditingPurchase.Id);
                    if (purchase != null)
                    {
                        purchase.ProductId = SelectedProductForPurchase.Id;
                        purchase.ProductType = SelectedProductForPurchase.Category;
                        purchase.PurchaseDate = PurchaseDate.Date;
                        purchase.SupplierName = PurchaseSupplierName;
                        purchase.InvoiceNumber = PurchaseInvoiceNumber;
                        purchase.Quantity = PurchaseQty;
                        purchase.UnitPrice = PurchaseUnitPrice;
                        purchase.TotalCost = Math.Round(PurchaseQty * PurchaseUnitPrice, 2);
                        _dbContext.Entry(purchase).State = EntityState.Modified;
                        await _dbContext.SaveChangesAsync();
                    }

                    // Recalculate old day/product if changed
                    if (oldProductId != SelectedProductForPurchase.Id || oldPurchaseDate != PurchaseDate.Date)
                    {
                        var totalPurchasedOnOldDay = await _dbContext.OilDefPurchases
                            .Where(p => p.ProductId == oldProductId && p.PurchaseDate.Date == oldPurchaseDate)
                            .SumAsync(p => p.Quantity);

                        var oldLog = await _dbContext.OilDefDailyLogs
                            .FirstOrDefaultAsync(l => l.ProductId == oldProductId && l.LogDate.Date == oldPurchaseDate && l.AddedQuantity > 0);

                        if (oldLog != null)
                        {
                            oldLog.AddedQuantity = totalPurchasedOnOldDay;
                            if (oldLog.AddedQuantity == 0 && oldLog.SoldQuantity == 0 && oldLog.AdjustmentQuantity == 0)
                            {
                                _dbContext.OilDefDailyLogs.Remove(oldLog);
                            }
                            else
                            {
                                _dbContext.Entry(oldLog).State = EntityState.Modified;
                            }
                            await _dbContext.SaveChangesAsync();
                        }
                        await RecalculateRunningBalancesAsync(oldProductId, oldPurchaseDate);
                    }

                    // Recalculate new day/product
                    var totalPurchasedOnDay = await _dbContext.OilDefPurchases
                        .Where(p => p.ProductId == SelectedProductForPurchase.Id && p.PurchaseDate.Date == PurchaseDate.Date)
                        .SumAsync(p => p.Quantity);

                    var log = await _dbContext.OilDefDailyLogs
                        .FirstOrDefaultAsync(l => l.ProductId == SelectedProductForPurchase.Id && l.LogDate.Date == PurchaseDate.Date && l.AddedQuantity > 0);

                    if (log != null)
                    {
                        log.AddedQuantity = totalPurchasedOnDay;
                        _dbContext.Entry(log).State = EntityState.Modified;
                    }
                    else if (totalPurchasedOnDay > 0)
                    {
                        log = new OilDefDailyLog
                        {
                            LogDate = PurchaseDate.Date,
                            ProductId = SelectedProductForPurchase.Id,
                            ProductType = SelectedProductForPurchase.Category,
                            AddedQuantity = totalPurchasedOnDay
                        };
                        _dbContext.OilDefDailyLogs.Add(log);
                    }

                    await _dbContext.SaveChangesAsync();
                    await RecalculateRunningBalancesAsync(SelectedProductForPurchase.Id, PurchaseDate.Date);

                    savedSuccessfully = true;
                }
                else
                {
                    var newPurchase = new OilDefPurchase
                    {
                        ProductId = SelectedProductForPurchase!.Id,
                        ProductType = SelectedProductForPurchase.Category,
                        PurchaseDate = PurchaseDate.Date,
                        SupplierName = PurchaseSupplierName,
                        InvoiceNumber = PurchaseInvoiceNumber,
                        Quantity = PurchaseQty,
                        UnitPrice = PurchaseUnitPrice,
                        TotalCost = Math.Round(PurchaseQty * PurchaseUnitPrice, 2)
                    };
                    _dbContext.OilDefPurchases.Add(newPurchase);
                    await _dbContext.SaveChangesAsync();

                    // Aggregate total purchases of this product on this day to update AddedQuantity in log
                    var totalPurchasedOnDay = await _dbContext.OilDefPurchases
                        .Where(p => p.ProductId == SelectedProductForPurchase.Id && p.PurchaseDate.Date == PurchaseDate.Date)
                        .SumAsync(p => p.Quantity);

                    var log = await _dbContext.OilDefDailyLogs
                        .FirstOrDefaultAsync(l => l.ProductId == SelectedProductForPurchase.Id && l.LogDate.Date == PurchaseDate.Date && l.AddedQuantity > 0);

                    if (log != null)
                    {
                        log.AddedQuantity = totalPurchasedOnDay;
                        _dbContext.Entry(log).State = EntityState.Modified;
                    }
                    else
                    {
                        log = new OilDefDailyLog
                        {
                            LogDate = PurchaseDate.Date,
                            ProductId = SelectedProductForPurchase.Id,
                            ProductType = SelectedProductForPurchase.Category,
                            AddedQuantity = totalPurchasedOnDay
                        };
                        _dbContext.OilDefDailyLogs.Add(log);
                    }

                    await _dbContext.SaveChangesAsync();
                    await RecalculateRunningBalancesAsync(SelectedProductForPurchase.Id, PurchaseDate.Date);

                    savedSuccessfully = true;
                }
            }

            if (savedSuccessfully)
            {
                ShowUiMessage(
                    EditingPurchase != null
                        ? "Purchase invoice updated and stock recalculated!"
                        : "Purchase invoice logged and stock updated!",
                    "PyroSync — Success",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            // Reset
            PurchaseSupplierName = string.Empty;
            PurchaseInvoiceNumber = string.Empty;
            PurchaseQty = 0;
            PurchaseUnitPrice = 0;
            EditingPurchase = null; // Clear edit state

            await LoadDashboardDataAsync();
            await LoadProductsAsync();
            await LoadHistoryAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to save purchase");
            MessageBox.Show($"Error saving purchase: {ex.Message}", "PyroSync — Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsLoading = false; }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task SaveAdjustmentAsync()
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Save Oil & DEF stock adjustment");
        if (SelectedProduct == null)
        {
            MessageBox.Show("Please select a product.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (AdjustmentQty == 0)
        {
            MessageBox.Show("Adjustment quantity cannot be zero.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsLoading = true;
        try
        {
            // Determine effective adjustment quantity (Expired Items, Damaged Stock, Supplier Return reduce stock)
            double effectiveQty = AdjustmentQty;
            if (string.Equals(SelectedAdjustmentType, "Expired Item", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(SelectedAdjustmentType, "Damaged Stock", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(SelectedAdjustmentType, "Supplier Return", StringComparison.OrdinalIgnoreCase))
            {
                effectiveQty = -Math.Abs(AdjustmentQty);
            }

            await using (await TryBeginSaveScopeAsync())
            {
                // If editing, validate same day edit restriction
                if (EditingAdjustmentLog != null)
                {
                    if (EditingAdjustmentLog.LogDate.Date != DateTime.Today)
                    {
                        ShowUiMessage("Mistaken entries can only be edited on the same day.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    var logToEdit = await _dbContext.OilDefDailyLogs.FindAsync(EditingAdjustmentLog.Id);
                    if (logToEdit != null)
                    {
                        logToEdit.ProductId = SelectedProduct.Id;
                        logToEdit.ProductType = SelectedProduct.Category;
                        logToEdit.AdjustmentQuantity = effectiveQty;
                        logToEdit.AdjustmentType = SelectedAdjustmentType;
                        logToEdit.Remarks = AdjustmentRemarks;
                        logToEdit.LogDate = AdjustmentDate.Date.Add(DateTime.Now.TimeOfDay);
                        _dbContext.Entry(logToEdit).State = EntityState.Modified;
                    }
                }
                else
                {
                    var newAdjustmentLog = new OilDefDailyLog
                    {
                        LogDate = AdjustmentDate.Date == DateTime.Today ? DateTime.Now : AdjustmentDate.Date,
                        ProductId = SelectedProduct.Id,
                        ProductType = SelectedProduct.Category,
                        AdjustmentQuantity = effectiveQty,
                        AdjustmentType = SelectedAdjustmentType,
                        Remarks = AdjustmentRemarks,
                        AddedQuantity = 0,
                        SoldQuantity = 0
                    };
                    _dbContext.OilDefDailyLogs.Add(newAdjustmentLog);
                }

                await _dbContext.SaveChangesAsync();
                await RecalculateRunningBalancesAsync(SelectedProduct.Id, AdjustmentDate.Date);
            }

            ShowUiMessage("Stock adjustment applied successfully!", "PyroSync — Success", MessageBoxButton.OK, MessageBoxImage.Information);

            // Reset
            AdjustmentQty = 0;
            AdjustmentRemarks = string.Empty;
            EditingAdjustmentLog = null; // Clear edit state

            await LoadDashboardDataAsync();
            await LoadProductsAsync();
            await LoadHistoryAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to save adjustment");
            MessageBox.Show($"Error saving adjustment: {ex.Message}", "PyroSync — Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsLoading = false; }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private void EditProduct(ProductMaster product)
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Edit Oil & DEF product");
        EditingProduct = product;
        NewProductName = product.ProductName;
        NewProductCategory = product.Category;
        NewProductUnit = product.Unit;
        NewProductDefaultSaleRate = product.DefaultSaleRate;
    }

    [RelayCommand]
    private void CancelEditProduct()
    {
        EditingProduct = null;
        NewProductName = string.Empty;
        NewProductCategory = "Oil";
        NewProductUnit = "Litre";
        NewProductDefaultSaleRate = 0;
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task SaveProductMasterAsync()
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Save Oil & DEF product catalog item");
        if (string.IsNullOrWhiteSpace(NewProductName))
        {
            ShowUiMessage("Product Name is required.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (NewProductDefaultSaleRate <= 0)
        {
            ShowUiMessage("Default Sale Rate must be greater than zero.", "PyroSync — Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsLoading = true;
        try
        {
            if (EditingProduct != null)
            {
                var tracked = await _dbContext.ProductMasters.FindAsync(EditingProduct.Id);
                if (tracked != null)
                {
                    tracked.ProductName = NewProductName.Trim();
                    tracked.Category = NewProductCategory;
                    tracked.Unit = NewProductUnit;
                    tracked.DefaultSaleRate = NewProductDefaultSaleRate;
                    _dbContext.Entry(tracked).State = EntityState.Modified;
                    await _dbContext.SaveChangesAsync();
                    ShowUiMessage("Product updated successfully!", "PyroSync — Success", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            else
            {
                var exists = await _dbContext.ProductMasters
                    .AnyAsync(p => p.ProductName.ToLower() == NewProductName.Trim().ToLower());
                if (exists)
                {
                    ShowUiMessage($"Product '{NewProductName.Trim()}' already exists in the catalog.", "Duplicate Product", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var product = new ProductMaster
                {
                    ProductName = NewProductName.Trim(),
                    Category = NewProductCategory,
                    Unit = NewProductUnit,
                    DefaultSaleRate = NewProductDefaultSaleRate,
                    IsActive = true
                };
                _dbContext.ProductMasters.Add(product);
                await _dbContext.SaveChangesAsync();
                ShowUiMessage("Product added to catalog successfully!", "PyroSync — Success", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            // Reset
            CancelEditProduct();
            await LoadProductsAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to save product master");
            ShowUiMessage($"Error saving product: {ex.Message}", "PyroSync — Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsLoading = false; }
    }

    [RelayCommand(CanExecute = nameof(CanManageOilDef))]
    private async Task DeleteProductAsync(ProductMaster product)
    {
        if (!CanManageOilDef) return;
        _managementService.EnsureAuthorized("Deactivate Oil & DEF product catalog item");
        if (Environment.GetEnvironmentVariable("FUELPRO_ENV") != "TEST")
        {
            var confirm = MessageBox.Show($"Are you sure you want to delete '{product.ProductName}'? This will deactivate the product but preserve historical records.", 
                "Confirm Deactivate", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        IsLoading = true;
        try
        {
            var tracked = await _dbContext.ProductMasters.FindAsync(product.Id);
            if (tracked != null)
            {
                tracked.IsActive = false;
                _dbContext.Entry(tracked).State = EntityState.Modified;
                await _dbContext.SaveChangesAsync();
                ShowUiMessage("Product deactivated successfully.", "PyroSync — Success", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            await LoadProductsAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to deactivate product");
            ShowUiMessage($"Error deactivating product: {ex.Message}", "PyroSync — Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    private async Task PrintReportAsync()
    {
        IsLoading = true;
        try
        {
            var start = StartDate.Date;
            var endOfDay = EndDate.Date.AddDays(1);

            // Build the print DTO structure
            var products = await _dbContext.ProductMasters.Where(p => p.IsActive).ToListAsync();

            var oilProducts = products.Where(p => p.Category == "Oil").ToList();
            var defProducts = products.Where(p => p.Category == "DEF").ToList();

            async Task<List<object>> BuildProductPrintRows(List<ProductMaster> prodList)
            {
                var rows = new List<object>();
                foreach (var product in prodList)
                {
                    // opening
                    var lastLogBefore = await _dbContext.OilDefDailyLogs
                        .Where(l => l.ProductId == product.Id && l.LogDate < start)
                        .OrderByDescending(l => l.LogDate)
                        .ThenByDescending(l => l.Id)
                        .FirstOrDefaultAsync();
                    double opening = lastLogBefore?.RemainingStock ?? 0.0;

                    // closing
                    var lastLogInRange = await _dbContext.OilDefDailyLogs
                        .Where(l => l.ProductId == product.Id && l.LogDate >= start && l.LogDate < endOfDay)
                        .OrderByDescending(l => l.LogDate)
                        .ThenByDescending(l => l.Id)
                        .FirstOrDefaultAsync();
                    double closing = lastLogInRange?.RemainingStock ?? opening;

                    // purchases
                    var purchases = await _dbContext.OilDefPurchases
                        .Where(p => p.ProductId == product.Id && p.PurchaseDate >= start && p.PurchaseDate < endOfDay)
                        .ToListAsync();
                    double pQty = purchases.Sum(p => p.Quantity);
                    double pVal = purchases.Sum(p => p.TotalCost);

                    double avgCost = 0.0;
                    if (pQty > 0)
                    {
                        avgCost = pVal / pQty;
                    }
                    else
                    {
                        var lastPurchase = await _dbContext.OilDefPurchases
                            .Where(p => p.ProductId == product.Id && p.PurchaseDate < start)
                            .OrderByDescending(p => p.PurchaseDate)
                            .FirstOrDefaultAsync();
                        avgCost = lastPurchase?.UnitPrice ?? product.DefaultSaleRate * 0.8;
                    }

                    // sales and adjustments
                    var logs = await _dbContext.OilDefDailyLogs
                        .Where(l => l.ProductId == product.Id && l.LogDate >= start && l.LogDate < endOfDay)
                        .ToListAsync();
                    double sQty = logs.Sum(l => l.SoldQuantity);
                    double sVal = logs.Sum(l => l.SoldQuantity * (l.OverrideSaleRate ?? product.DefaultSaleRate));
                    double adjQty = logs.Sum(l => l.AdjustmentQuantity);

                    double profit = sVal - (sQty * avgCost);

                    rows.Add(new
                    {
                        productName = product.ProductName,
                        unit = product.Unit,
                        openingStock = opening,
                        purchasedQty = pQty,
                        soldQty = sQty,
                        adjustedQty = adjQty,
                        closingStock = closing,
                        purchaseValue = pVal,
                        salesValue = sVal,
                        profit = profit
                    });
                }
                return rows;
            }

            var oilRows = await BuildProductPrintRows(oilProducts);
            var defRows = await BuildProductPrintRows(defProducts);

            // Fetch adjustments in range
            var adjustmentsList = await _dbContext.OilDefDailyLogs
                .Include(l => l.Product)
                .Where(l => l.LogDate >= start && l.LogDate < endOfDay && l.AdjustmentQuantity != 0)
                .OrderByDescending(l => l.LogDate)
                .ThenByDescending(l => l.Id)
                .Select(adj => new
                {
                    date = adj.LogDate.ToString("dd-MMM-yyyy hh:mm tt"),
                    productName = adj.Product != null ? adj.Product.ProductName : adj.ProductType,
                    category = adj.Product != null ? adj.Product.Category : adj.ProductType,
                    unit = adj.Product != null ? adj.Product.Unit : "Units",
                    adjustmentQty = adj.AdjustmentQuantity,
                    remainingStock = adj.RemainingStock,
                    type = !string.IsNullOrWhiteSpace(adj.AdjustmentType) ? adj.AdjustmentType : "—",
                    remarks = adj.Remarks ?? ""
                })
                .ToListAsync();

            var oilProdIds = oilProducts.Select(p => p.Id).ToList();
            var defProdIds = defProducts.Select(p => p.Id).ToList();

            var oilAdjustedQty = await _dbContext.OilDefDailyLogs
                .Where(l => l.LogDate >= start && l.LogDate < endOfDay && oilProdIds.Contains(l.ProductId))
                .SumAsync(l => l.AdjustmentQuantity);

            var defAdjustedQty = await _dbContext.OilDefDailyLogs
                .Where(l => l.LogDate >= start && l.LogDate < endOfDay && defProdIds.Contains(l.ProductId))
                .SumAsync(l => l.AdjustmentQuantity);

            // Calculate total adjustment loss
            double totalAdjustmentLoss = 0;
            var negAdjustments = await _dbContext.OilDefDailyLogs
                .Include(l => l.Product)
                .Where(l => l.LogDate >= start && l.LogDate < endOfDay && l.AdjustmentQuantity < 0)
                .ToListAsync();
            foreach (var neg in negAdjustments)
            {
                double rate = neg.OverrideSaleRate ?? neg.Product?.DefaultSaleRate ?? 0;
                totalAdjustmentLoss += Math.Abs(neg.AdjustmentQuantity) * rate;
            }

            var settings = await _dbContext.Settings.FirstOrDefaultAsync();
            var stationName = !string.IsNullOrWhiteSpace(settings?.StationDisplayName) ? settings.StationDisplayName : (!string.IsNullOrWhiteSpace(settings?.PumpStationName) ? settings.PumpStationName : "Mitali Service Station");

            var payload = new
            {
                stationName = stationName,
                startDate = StartDate.ToString("dd-MMM-yyyy"),
                endDate = EndDate.ToString("dd-MMM-yyyy"),
                oilProducts = oilRows,
                defProducts = defRows,
                adjustments = adjustmentsList,
                totalAdjustmentLoss = totalAdjustmentLoss,
                totalSalesRevenue = OilSalesValue + DefSalesValue,
                totalProfit = OilGrossProfit + DefGrossProfit,
                oilSummary = new
                {
                    openingStock = OilOpening,
                    purchasedQty = OilPurchasedQty,
                    soldQty = OilSoldQty,
                    adjustedQty = oilAdjustedQty,
                    closingStock = OilClosing,
                    purchaseValue = OilPurchaseValue,
                    salesValue = OilSalesValue,
                    profit = OilGrossProfit
                },
                defSummary = new
                {
                    openingStock = DefOpening,
                    purchasedQty = DefPurchasedQty,
                    soldQty = DefSoldQty,
                    adjustedQty = defAdjustedQty,
                    closingStock = DefClosing,
                    purchaseValue = DefPurchaseValue,
                    salesValue = DefSalesValue,
                    profit = DefGrossProfit
                }
            };

            _printService.PrintOilDefSummary(payload);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to print Oil & DEF summary report");
            MessageBox.Show($"Failed to print report: {ex.Message}", "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsLoading = false; }
    }

    private async Task RecalculateRunningBalancesAsync(int productId, DateTime fromDate)
    {
        try
        {
            var from = fromDate.Date;
            var prevLog = await _dbContext.OilDefDailyLogs
                .Where(l => l.ProductId == productId && l.LogDate.Date < from)
                .OrderByDescending(l => l.LogDate)
                .ThenByDescending(l => l.Id)
                .FirstOrDefaultAsync();

            double prevRemaining = 0.0;
            if (prevLog != null)
            {
                prevRemaining = prevLog.RemainingStock;
            }
            else
            {
                var monthInv = await _dbContext.OilDefInventories
                    .Where(i => i.ProductId == productId && i.Year == from.Year && i.Month == from.Month)
                    .FirstOrDefaultAsync();
                prevRemaining = monthInv?.OpeningStock ?? 0.0;
            }

            var subsequentLogs = await _dbContext.OilDefDailyLogs
                .Where(l => l.ProductId == productId && l.LogDate.Date >= from)
                .OrderBy(l => l.LogDate)
                .ThenBy(l => l.Id)
                .ToListAsync();

            double running = prevRemaining;
            foreach (var log in subsequentLogs)
            {
                running = running + log.AddedQuantity - log.SoldQuantity + log.AdjustmentQuantity;
                log.RemainingStock = running;
                _dbContext.Entry(log).State = EntityState.Modified;
            }

            await _dbContext.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to recalculate running balances for product {ProductId}", productId);
        }
    }
}
