using System;

using System.Collections.Generic;

using System.Diagnostics;

using System.IO;

using System.Linq;

using System.Reflection;

using System.Text;

using System.Text.Json;

using System.Text.Json.Serialization;

using System.Threading.Tasks;

using System.Windows;

using FuelPro.Core.DTOs;

using FuelPro.Core.Services;

using FuelPro.Data;

using Microsoft.Extensions.DependencyInjection;

using Serilog;



namespace FuelPro.UI.Printing;



/// <summary>

/// Handles the end-to-end print flow:

///   1. Load HTML template (embedded resource or file fallback).

///   2. Inject JSON data by replacing the INJECT_JSON_HERE marker.

///   3. Write to a temp file.

///   4. Open in the user's default browser (Chrome/Edge — full CSS support).

///   5. The template's toolbar has a Print button; user clicks it.

///   6. Temp file auto-cleaned after 5 minutes.

/// </summary>

public class PrintReadinessResult

{

    public bool IsReady { get; set; }

    public string? Reason { get; set; }



    public static PrintReadinessResult Success() => new() { IsReady = true };

    public static PrintReadinessResult Block(string reason) => new() { IsReady = false, Reason = reason };

}



public class PrintService

{

    private readonly ILogger _logger = Log.ForContext<PrintService>();



    private static readonly JsonSerializerOptions _jsonOptions = new()

    {

        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,

        WriteIndented = false,

        DefaultIgnoreCondition = JsonIgnoreCondition.Never

    };



    private const string MARKER = "/* INJECT_JSON_HERE */{}";



    #region Print Readiness Validation

    public static PrintReadinessResult ValidateShiftReportReadiness(ShiftReportDto? data)

    {

        if (data == null)

            return PrintReadinessResult.Block("Report data has not finished loading. Please wait for the shift data to load and try again.");



        if (string.IsNullOrWhiteSpace(data.DateString) && string.IsNullOrWhiteSpace(data.ShiftLabel))

            return PrintReadinessResult.Block("Shift identification is missing. Please reselect the shift and generate the report.");



        if (data.Cash1 == null || data.Cash2 == null || data.Cash3 == null)

            return PrintReadinessResult.Block("Cash denomination structures are not initialized. Please refresh the shift data.");



        if (data.Cash1.GrandTotal < -0.001 || data.Cash2.GrandTotal < -0.001 || data.Cash3.GrandTotal < -0.001)

            return PrintReadinessResult.Block("Physical cash totals cannot be negative. Please check entered cash amounts.");



        if (data.TotalFuelAmount < -0.001)

            return PrintReadinessResult.Block("Total fuel sales cannot be negative. Please check nozzle meter readings.");



        if (data.DsmSummaryRows == null)

            return PrintReadinessResult.Block("DSM summary collection is not initialized. Please reload the report.");



        if (data.FuelSales == null)

            return PrintReadinessResult.Block("Fuel sales collection is not initialized. Please reload the report.");



        if (data.CreditorRows == null)

            return PrintReadinessResult.Block("Debtor entries collection is not initialized. Please reload the report.");



        if (data.ExpenseRows == null)

            return PrintReadinessResult.Block("Expense collection is not initialized. Please reload the report.");



        if (data.CollectionBreakdown == null)

            return PrintReadinessResult.Block("Collection breakdown data is not initialized. Please reload the report.");



        return PrintReadinessResult.Success();

    }



    public static PrintReadinessResult ValidateDayReportReadiness(DayReportDto? data)

    {

        if (data == null)

            return PrintReadinessResult.Block("Day Total report data has not finished loading. Please wait for data to load and try again.");



        if (string.IsNullOrWhiteSpace(data.DateString))

            return PrintReadinessResult.Block("Report date is missing. Please select a valid date range and reload.");



        if (data.Cash1 == null || data.Cash2 == null || data.Cash3 == null)

            return PrintReadinessResult.Block("Cash denomination structures are not initialized. Please reload the report.");



        if (data.Cash1.GrandTotal < -0.001 || data.Cash2.GrandTotal < -0.001 || data.Cash3.GrandTotal < -0.001)

            return PrintReadinessResult.Block("Physical cash totals cannot be negative. Please check entered cash amounts.");



        if (data.TotalFuelAmount < -0.001)

            return PrintReadinessResult.Block("Total fuel sales cannot be negative. Please check nozzle meter readings.");



        if (data.CreditorRows == null)

            return PrintReadinessResult.Block("Debtor records collection is not initialized. Please reload the report.");



        if (data.ExpenseRows == null)

            return PrintReadinessResult.Block("Expense records collection is not initialized. Please reload the report.");



        if (data.FuelSales == null || data.DsmSummaryRows == null)

            return PrintReadinessResult.Block("Report summary collections are not initialized. Please reload the report.");



        return PrintReadinessResult.Success();

    }



    public static PrintReadinessResult ValidateDsmSheetReadiness(FuelPro.Core.DTOs.DsmSheetPrintData? data)

    {

        if (data == null)

            return PrintReadinessResult.Block("DSM Sheet data has not finished loading. Please select a valid DSM entry and try again.");



        if (string.IsNullOrWhiteSpace(data.DsmName) && string.IsNullOrWhiteSpace(data.PumpNo))

            return PrintReadinessResult.Block("DSM details and pump identification are missing. Please reload the entry.");



        if (data.GrossSales < -0.001)

            return PrintReadinessResult.Block("Gross sales cannot be negative. Please check nozzle meter readings.");



        if (data.Payments == null)

            return PrintReadinessResult.Block("Payment collection details are not initialized. Please reload the DSM sheet.");



        if (data.Creditors == null)

            return PrintReadinessResult.Block("Debtor records collection is not initialized. Please reload the DSM sheet.");



        if (data.Expenses == null)

            return PrintReadinessResult.Block("Expense collection is not initialized. Please reload the DSM sheet.");



        if (data.NozzleRows == null)

            return PrintReadinessResult.Block("Nozzle readings collection is not initialized. Please reload the DSM sheet.");



        return PrintReadinessResult.Success();

    }

    #endregion



    private string GetSerializedJsonWithLogoAndStationName(object data)

    {

        // 1. Get station profile dynamically from Settings

        string stationName = "FuelPro Service Station";

        string stationSubtitle = "";

        string stationAddress = "";

        string stationContact = "";

        string oilCompany = "BPCL";

        string? customLogoPath = null;



        try

        {

            var dbContext = App.Services?.GetService(typeof(FuelProDbContext)) as FuelProDbContext;

            if (dbContext != null)

            {

                var settings = dbContext.Settings.FirstOrDefault();

                if (settings != null)

                {

                    if (!string.IsNullOrWhiteSpace(settings.StationDisplayName)) stationName = settings.StationDisplayName;

                    stationSubtitle = settings.StationSubtitle ?? "";

                    stationAddress = settings.StationAddress ?? "";

                    stationContact = settings.StationContact ?? "";

                    if (!string.IsNullOrWhiteSpace(settings.OilCompany)) oilCompany = settings.OilCompany;

                    customLogoPath = settings.CustomLogoPath;

                }

            }

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "Failed to get station profile from DB for print");

        }



        // 2. Get base64 logo (custom -> oil company logo -> default)

        string logoBase64 = "";

        try

        {

            string? logoFilePath = null;

            if (!string.IsNullOrWhiteSpace(customLogoPath) && File.Exists(customLogoPath))

            {

                logoFilePath = customLogoPath;

            }

            else

            {

                var exeDir = AppDomain.CurrentDomain.BaseDirectory;

                // If BPCL, search for bpcl logo asset

                if (string.Equals(oilCompany, "BPCL", StringComparison.OrdinalIgnoreCase))

                {

                    var bpclCandidates = new[]

                    {

                        Path.Combine(exeDir, "Resources", "Logos", "bpcl_logo.png"),

                        Path.Combine(exeDir, "..", "..", "..", "..", "src", "FuelPro.UI", "Resources", "Logos", "bpcl_logo.png"),

                        Path.Combine(exeDir, "bpcl_logo.png"),

                        @"C:\Users\jadha\.gemini\antigravity-ide\brain\c97c57e8-a122-4e7b-8f04-aae2f2d08570\bpcl_logo_clean.png"

                    };

                    logoFilePath = bpclCandidates.FirstOrDefault(File.Exists);

                }



                if (string.IsNullOrEmpty(logoFilePath) || !File.Exists(logoFilePath))

                {

                    logoFilePath = App.GetLogoPath(isDark: false);

                }

            }



            if (!string.IsNullOrEmpty(logoFilePath) && File.Exists(logoFilePath))

            {

                var bytes = File.ReadAllBytes(logoFilePath);

                var ext = Path.GetExtension(logoFilePath).TrimStart('.').ToLower();

                if (ext == "jpg") ext = "jpeg";

                logoBase64 = $"data:image/{ext};base64,{Convert.ToBase64String(bytes)}";

            }

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "Failed to encode logo to base64 for print");

        }



        // 3. Serialize data, parse it, and inject logo and stationName

        try

        {

            var serialized = JsonSerializer.Serialize(data, _jsonOptions);

            using var doc = JsonDocument.Parse(serialized);

            var dictionary = new Dictionary<string, object>();



            // Populate from existing properties

            foreach (var prop in doc.RootElement.EnumerateObject())

            {

                dictionary[prop.Name] = prop.Value;

            }



            // Inject dynamic station details, logo and timestamp

            dictionary["stationName"] = stationName;

            dictionary["stationSubtitle"] = stationSubtitle;

            dictionary["stationAddress"] = stationAddress;

            dictionary["stationContact"] = stationContact;

            dictionary["oilCompany"] = oilCompany;

            dictionary["logo"] = logoBase64;

            dictionary["generatedAt"] = DateTime.Now.ToString("dd MMM yyyy, hh:mm tt");



            var featureService = App.Services?.GetService<IFeatureToggleService>();

            if (featureService != null)

            {

                dictionary["isDsmPersonalDebtorVisible"] = featureService.IsFeatureEnabled("Admin_DsmPersonalDebtor", true);

                dictionary["isPersonalLedgerEnabled"] = featureService.IsFeatureEnabled("Operations_PersonalLedger", true);

                dictionary["personalLedgerTitle"] = featureService.GetFeatureDisplayName("Operations_PersonalLedger", "Personal Ledger");

                dictionary["isUnifiedDsmEntryEnabled"] = featureService.IsFeatureEnabled("UnifiedDsmEntryEnabled", false);

                dictionary["includeDebtorRepaymentInFinalReconciliation"] = featureService.IsFeatureEnabled("Reconciliation_IncludeDebtorRepayment", false);

            }



            var colTypeService = App.Services?.GetService<ICollectionTypeService>();

            if (colTypeService != null)

            {

                try

                {

                    var activeTypes = colTypeService.GetActiveCollectionTypesAsync().GetAwaiter().GetResult();

                    dictionary["collectionTypes"] = activeTypes.Select(c => new {

                        code = c.Code,

                        displayName = c.DisplayName,

                        category = c.Category,

                        hasTidBatch = c.HasTidBatch,

                        displayOrder = c.DisplayOrder,

                        isActive = c.IsActive

                    }).ToList();

                }

                catch { }

            }



            return JsonSerializer.Serialize(dictionary, _jsonOptions);

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "Failed to inject logo and stationName to json");

            return JsonSerializer.Serialize(data, _jsonOptions);

        }

    }



    /// <summary>

    /// Builds the temp HTML, opens in default browser for printing.

    /// Call from the UI thread.

    /// </summary>

    public void PrintFinalCalculation(ShiftReportDto data)

    {

        var readiness = ValidateShiftReportReadiness(data);

        if (!readiness.IsReady)

        {

            _logger.Warning("PrintFinalCalculation blocked: {Reason}", readiness.Reason);

            MessageBox.Show($"{readiness.Reason}\n\nPlease reload the data and try again.", "Print Incomplete", MessageBoxButton.OK, MessageBoxImage.Warning);

            return;

        }



        try

        {

            _logger.Information("PrintFinalCalculation started for {Date} Shift {Shift}",

                data.DateString, data.ShiftLabel);



            // STEP A: Read template

            var templateHtml = LoadTemplate();



            // STEP B: Serialize data to JSON with logo and stationName

            var json = GetSerializedJsonWithLogoAndStationName(data);



            // STEP C: Inject JSON into template

            if (!templateHtml.Contains(MARKER))

            {

                _logger.Error("Print template injection marker not found. Template may be outdated.");

                MessageBox.Show(

                    "Print template is outdated. Please reinstall the application.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);



            // STEP D: Write to unique temp file

            var tempFile = Path.Combine(

                Path.GetTempPath(),

                $"PyroSyncPrint_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            _logger.Information("Print temp file written: {Path}", tempFile);



            // STEP E: Open in default browser (Chrome/Edge — full CSS support)

            Process.Start(new ProcessStartInfo

            {

                FileName = tempFile,

                UseShellExecute = true

            });



            // STEP F: Schedule temp file cleanup after 5 minutes

            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); }

                catch { /* ignore cleanup errors */ }

            });



            _logger.Information("PrintFinalCalculation opened in browser: {File}", tempFile);

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintFinalCalculation failed");

            MessageBox.Show(

                $"Print failed.\n\nError: {ex.Message}\n\nSee log for details.",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    /// <summary>

    /// Prints the Day Total report by injecting JSON into the Day Total template.

    /// </summary>

    public void PrintDayTotal(DayReportDto data)

    {

        var readiness = ValidateDayReportReadiness(data);

        if (!readiness.IsReady)

        {

            _logger.Warning("PrintDayTotal blocked: {Reason}", readiness.Reason);

            MessageBox.Show($"{readiness.Reason}\n\nPlease reload the data and try again.", "Print Incomplete", MessageBoxButton.OK, MessageBoxImage.Warning);

            return;

        }



        try

        {

            var json = GetSerializedJsonWithLogoAndStationName(data);

            var templateHtml = LoadDayTotalTemplate();



            if (!templateHtml.Contains(MARKER))

            {

                MessageBox.Show("Day Total print template is outdated.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"PyroSyncDayTotal_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);



            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintDayTotal failed");

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    /// <summary>

    /// Prints the Card Settlement report.

    /// </summary>

    public void PrintDayTotalMdes(DayTotalMdesPrintData data)
    {
        if (data == null)
        {
            MessageBox.Show("MDES report data is not loaded. Please load day data first.",
                "Print Incomplete", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var json = GetSerializedJsonWithLogoAndStationName(data);
            var templateHtml = LoadNamedTemplate("DayTotalMdesPrintTemplate.html");

            if (!templateHtml.Contains(MARKER))
            {
                MessageBox.Show("Day Total MDES print template is outdated.",
                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var finalHtml = templateHtml.Replace(MARKER, json);
            var tempFile = Path.Combine(Path.GetTempPath(),
                $"PyroSyncDayTotalMDES_{DateTime.Now:yyyyMMddHHmmss}.html");

            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);
            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });

            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            });
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "PrintDayTotalMdes failed");
            MessageBox.Show($"Print MDES failed.\n\nError: {ex.Message}",
                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void PrintCardSettlement(object data)

    {

        try

        {

            var json = GetSerializedJsonWithLogoAndStationName(data);

            var templateHtml = LoadNamedTemplate("CardSettlementPrintTemplate.html");



            if (!templateHtml.Contains(MARKER))

            {

                MessageBox.Show("Card Settlement print template is outdated.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"PyroSyncCardSettlement_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintCardSettlement failed");

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    /// <summary>

    /// Prints an individual DSM Entry Sheet (9 sections: header, nozzles, payments,

    /// cash denomination, creditors, expenses, testing, reconciliation, signatures).

    /// </summary>

    public void PrintDsmSheet(FuelPro.Core.DTOs.DsmSheetPrintData data)

    {

        var readiness = ValidateDsmSheetReadiness(data);

        if (!readiness.IsReady)

        {

            _logger.Warning("PrintDsmSheet blocked: {Reason}", readiness.Reason);

            MessageBox.Show($"{readiness.Reason}\n\nPlease reload the data and try again.", "Print Incomplete", MessageBoxButton.OK, MessageBoxImage.Warning);

            return;

        }



        try

        {

            var json = GetSerializedJsonWithLogoAndStationName(data);

            var templateHtml = LoadNamedTemplate("DsmSheetPrintTemplate.html");



            if (!templateHtml.Contains(MARKER))

            {

                MessageBox.Show("DSM Sheet print template is outdated.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"PyroSyncDsmSheet_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintDsmSheet failed");

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    /// <summary>

    /// Prints the Shift Summary report — lists all DSM entries for the shift with totals.

    /// </summary>

    public void PrintShiftSummary(FuelPro.Core.DTOs.ShiftSummaryPrintData data)

    {

        try

        {

            var json = GetSerializedJsonWithLogoAndStationName(data);

            var templateHtml = LoadNamedTemplate("ShiftSummaryPrintTemplate.html");



            if (!templateHtml.Contains(MARKER))

            {

                MessageBox.Show("Shift Summary print template is outdated.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"PyroSyncShiftSummary_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintShiftSummary failed");

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    /// <summary>

    /// Prints the Monthly Profit &amp; Loss Statement report.

    /// </summary>

    public void PrintMonthlyPL(object data)

    {

        try

        {

            var json = GetSerializedJsonWithLogoAndStationName(data);

            var templateHtml = LoadNamedTemplate("MonthlyPLPrintTemplate.html");



            if (!templateHtml.Contains(MARKER))

            {

                MessageBox.Show("Monthly P&L print template is outdated.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"PyroSyncMonthlyPL_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintMonthlyPL failed");

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    public void PrintOilDefSummary(object data)

    {

        try

        {

            var json = GetSerializedJsonWithLogoAndStationName(data);

            var templateHtml = LoadNamedTemplate("OilDefSummaryPrintTemplate.html");



            if (!templateHtml.Contains(MARKER))

            {

                MessageBox.Show("Oil & DEF Summary print template is outdated.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"PyroSyncOilDefSummary_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintOilDefSummary failed");

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    private string LoadDayTotalTemplate()

    {

        return LoadNamedTemplate("DayTotalPrintTemplate.html");

    }



    /// <summary>

    /// Generic template loader — tries embedded resource first, then file fallback.

    /// </summary>

    private string LoadNamedTemplate(string fileName)

    {

        var assembly = Assembly.GetExecutingAssembly();

        var resourceName = assembly.GetManifestResourceNames()

            .FirstOrDefault(n => n.EndsWith(fileName));



        if (resourceName != null)

        {

            using var stream = assembly.GetManifestResourceStream(resourceName)!;

            using var reader = new StreamReader(stream);

            return reader.ReadToEnd();

        }



        var exeDir = AppDomain.CurrentDomain.BaseDirectory;

        var path = Path.Combine(exeDir, "Printing", fileName);



        if (!File.Exists(path))

        {

            var srcPath = Path.Combine(exeDir, "..", "..", "..", "..",

                "FuelPro.UI", "Printing", fileName);

            path = Path.GetFullPath(srcPath);

        }



        if (!File.Exists(path))

            throw new FileNotFoundException($"Print template not found: {fileName}", path);



        return File.ReadAllText(path, Encoding.UTF8);

    }



    /// <summary>

    /// Loads the FinalCalculation HTML template — delegates to generic loader.

    /// </summary>

    private string LoadTemplate()

    {

        _logger.Debug("Loading FinalCalculationPrintTemplate.html");

        return LoadNamedTemplate("FinalCalculationPrintTemplate.html");

    }



    public string GenerateDebtorLedgerHtml(DebtorLedgerPrintData data)

    {

        var json = GetSerializedJsonWithLogoAndStationName(data);

        var templateHtml = LoadNamedTemplate("DebtorLedgerPrintTemplate.html");



        if (!templateHtml.Contains(MARKER))

        {

            throw new InvalidOperationException("Debtor Ledger print template is outdated.");

        }



        return templateHtml.Replace(MARKER, json);

    }



    public void PrintDebtorLedger(DebtorLedgerPrintData data)

    {

        try

        {

            var finalHtml = GenerateDebtorLedgerHtml(data);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"PyroSyncDebtorLedger_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintDebtorLedger failed");

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    public string GenerateDebtorLedgerPdf(DebtorLedgerPrintData data)

    {

        var finalHtml = GenerateDebtorLedgerHtml(data);

        var tempHtml = Path.Combine(Path.GetTempPath(),

            $"PyroSyncDebtorLedger_{DateTime.Now:yyyyMMddHHmmss}.html");



        File.WriteAllText(tempHtml, finalHtml, Encoding.UTF8);



        var tempPdf = Path.Combine(Path.GetTempPath(),

            $"PyroSyncDebtorLedger_{DateTime.Now:yyyyMMddHHmmss}.pdf");



        var edgePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";

        if (!File.Exists(edgePath))

        {

            edgePath = "msedge.exe";

        }



        var startInfo = new ProcessStartInfo

        {

            FileName = edgePath,

            Arguments = $"--headless --print-to-pdf=\"{tempPdf}\" --no-margins \"{tempHtml}\"",

            UseShellExecute = false,

            CreateNoWindow = true

        };



        using (var process = Process.Start(startInfo))

        {

            if (process != null)

            {

                process.WaitForExit(15000);

            }

        }



        // Clean up temporary HTML file

        try { if (File.Exists(tempHtml)) File.Delete(tempHtml); } catch { }



        if (!File.Exists(tempPdf))

        {

            throw new FileNotFoundException("Failed to generate PDF. Microsoft Edge did not output a PDF file.");

        }



        return tempPdf;

    }



    public void PrintGenericGrid(GenericGridPrintData data)

    {

        try

        {

            var json = GetSerializedJsonWithLogoAndStationName(data);

            var templateHtml = LoadNamedTemplate("GenericGridPrintTemplate.html");



            if (!templateHtml.Contains(MARKER))

            {

                MessageBox.Show("Generic print template is outdated.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"PyroSyncReport_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintGenericGrid failed");

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    public void PrintOwnerDashboard(object data)

    {

        try

        {

            var json = GetSerializedJsonWithLogoAndStationName(data);

            var templateHtml = LoadNamedTemplate("OwnerDashboardPrintTemplate.html");



            if (!templateHtml.Contains(MARKER))

            {

                MessageBox.Show("Owner dashboard print template is outdated.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"PyroSyncOwnerDashboard_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "PrintOwnerDashboard failed");

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    private void PrintNamedTemplateHelper(string templateName, object data, string reportPrefix, string errorMessage)

    {

        try

        {

            var json = GetSerializedJsonWithLogoAndStationName(data);

            var templateHtml = LoadNamedTemplate(templateName);



            if (!templateHtml.Contains(MARKER))

            {

                MessageBox.Show($"{errorMessage} print template is outdated.",

                    "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

                return;

            }



            var finalHtml = templateHtml.Replace(MARKER, json);

            var tempFile = Path.Combine(Path.GetTempPath(),

                $"{reportPrefix}_{DateTime.Now:yyyyMMddHHmmss}.html");



            File.WriteAllText(tempFile, finalHtml, Encoding.UTF8);

            Process.Start(new ProcessStartInfo { FileName = tempFile, UseShellExecute = true });



            Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>

            {

                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }

            });

        }

        catch (Exception ex)

        {

            _logger.Error(ex, "{ReportPrefix} failed", reportPrefix);

            MessageBox.Show($"Print failed.\n\nError: {ex.Message}",

                "Print Error", MessageBoxButton.OK, MessageBoxImage.Error);

        }

    }



    public void PrintCollectionSummary(object data) =>

        PrintNamedTemplateHelper("CollectionSummaryPrintTemplate.html", data, "PyroSyncCollectionSummary", "Collection Summary");



    public void PrintDailyPerformance(object data) =>

        PrintNamedTemplateHelper("DailyPerformancePrintTemplate.html", data, "PyroSyncDailyPerformance", "Daily Performance");



    public void PrintExpenseAnalysis(object data) =>

        PrintNamedTemplateHelper("ExpenseAnalysisPrintTemplate.html", data, "PyroSyncExpenseAnalysis", "Expense Analysis");



    public void PrintMonthlyPerformance(object data) =>

        PrintNamedTemplateHelper("MonthlyPerformancePrintTemplate.html", data, "PyroSyncMonthlyPerformance", "Monthly Performance");



    public void PrintPersonalLedger(object data) =>

        PrintNamedTemplateHelper("PersonalLedgerPrintTemplate.html", data, "PyroSyncPersonalLedger", "Personal Ledger");



    public void PrintPumpExpenses(object data) =>

        PrintNamedTemplateHelper("PumpExpensesPrintTemplate.html", data, "PyroSyncPumpExpenses", "Pump Expenses");

}

