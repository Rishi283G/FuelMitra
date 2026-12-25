using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuelPro.Core.Common;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Data.Repositories;
using FuelPro.Maintenance;
using FuelPro.Sync;
using FuelPro.UI.Views;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FuelPro.Tests;

public class Group2RoleAndCredentialSecurityTests : IDisposable
{
    private readonly string _tempDir;

    public Group2RoleAndCredentialSecurityTests()
    {
        Environment.SetEnvironmentVariable("FUELPRO_ENV", "TEST");
        _tempDir = Path.Combine(Path.GetTempPath(), "PyroGroup2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    private static DbContextOptions<FuelProDbContext> CreateInMemoryOptions() =>
        new DbContextOptionsBuilder<FuelProDbContext>()
            .UseInMemoryDatabase("Group2_" + Guid.NewGuid().ToString("N"))
            .Options;

    [Fact]
    public void UserRole_DefaultValue_IsUnknownZero()
    {
        Assert.Equal(0, (int)UserRole.Unknown);
        Assert.Equal(UserRole.Unknown, default(UserRole));
    }

    [Theory]
    [InlineData("Admin", UserRole.Manager)]
    [InlineData("Manager", UserRole.Manager)]
    [InlineData("Operator", UserRole.Manager)]
    [InlineData("  manager  ", UserRole.Manager)]
    [InlineData("Owner", UserRole.Owner)]
    [InlineData("owner", UserRole.Owner)]
    [InlineData("Developer", UserRole.Developer)]
    [InlineData("  DEVELOPER ", UserRole.Developer)]
    public void TryParseRole_And_ParseRole_PreserveValidRoles(string rawRole, UserRole expected)
    {
        var ok = UserRoleExtensions.TryParseRole(rawRole, out var parsed);
        Assert.True(ok);
        Assert.Equal(expected, parsed);
        Assert.Equal(expected, UserRoleExtensions.ParseRole(rawRole));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Guest")]
    [InlineData("SuperAdmin")]
    [InlineData("Dev")]
    [InlineData("PortalOwner")]
    [InlineData("123")]
    public void TryParseRole_And_ParseRole_FailClosedOnInvalidRoles(string? rawRole)
    {
        var ok = UserRoleExtensions.TryParseRole(rawRole, out var parsed);
        Assert.False(ok);
        Assert.Equal(UserRole.Unknown, parsed);
        Assert.Equal(UserRole.Unknown, UserRoleExtensions.ParseRole(rawRole));
        Assert.NotEqual(UserRole.Developer, parsed);
        Assert.NotEqual(UserRole.Manager, parsed);
        Assert.NotEqual(UserRole.Owner, parsed);
    }

    [Fact]
    public async Task AuthService_BlocksUnknownRoleLogin_AndRejectsUnknownRoleCreation()
    {
        using var context = new FuelProDbContext(CreateInMemoryOptions());
        context.Users.AddRange(
            new User { Username = "BadRoleUser", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), Role = "CorruptedRole", IsActive = true },
            new User { Username = "EmptyRoleUser", PinHash = BCrypt.Net.BCrypt.HashPassword("1234"), Role = "", IsActive = true },
            new User { Username = "RealDev", PinHash = BCrypt.Net.BCrypt.HashPassword("9999"), Role = "Developer", IsActive = true });
        await context.SaveChangesAsync();

        var auth = new AuthService(new UserRepository(context));

        var badLogin = await auth.LoginAsync("BadRoleUser", "1234");
        Assert.False(badLogin.Success);
        Assert.Null(auth.CurrentUser);
        Assert.False(auth.IsDeveloper);
        Assert.False(auth.IsManager);
        Assert.False(auth.IsOwner);
        Assert.False(auth.CanManageOilDef);

        var emptyLogin = await auth.LoginAsync("EmptyRoleUser", "1234");
        Assert.False(emptyLogin.Success);
        Assert.Null(auth.CurrentUser);

        var createInvalid = await auth.CreateUserAsync("Attacker", "1234", "SuperUser");
        Assert.False(createInvalid.Success);

        var devLogin = await auth.LoginAsync("RealDev", "9999");
        Assert.True(devLogin.Success);
        Assert.True(auth.IsDeveloper);
    }

    [Fact]
    public async Task ComputerCapabilityService_DeniesAllPrivileges_WhenUserRoleIsUnknown()
    {
        using var context = new FuelProDbContext(CreateInMemoryOptions());
        var userRepo = new UserRepository(context);
        var auth = new AuthService(userRepo);

        // Simulate a corrupted role already loaded into CurrentUser
        context.Users.Add(new User
        {
            Username = "ValidTemp",
            PinHash = BCrypt.Net.BCrypt.HashPassword("1234"),
            Role = "Manager",
            IsActive = true
        });
        await context.SaveChangesAsync();
        Assert.True((await auth.LoginAsync("ValidTemp", "1234")).Success);
        auth.CurrentUser!.Role = "UnknownCorruptRole";

        Assert.Equal(UserRole.Unknown, auth.CurrentUser.ParsedRole);

        var services = new ServiceCollection();
        services.AddDbContext<FuelProDbContext>(o => o.UseInMemoryDatabase("Cap_" + Guid.NewGuid().ToString("N")));
        using var sp = services.BuildServiceProvider();
        var syncConfig = new SyncConfigService(sp);
        var cap = new ComputerCapabilityService(syncConfig, auth);

        Assert.False(cap.CanModifyOperationalData);
        Assert.False(cap.CanApproveDsmSubmissions);
        Assert.False(cap.CanManageDsmAccounts);
        Assert.False(cap.CanPushCloudSync);
        Assert.False(cap.CanManagePairing);
        Assert.False(cap.CanManageStationDevices);
    }

    [Fact]
    public void LoginView_CreateWindowForRole_ThrowsForUnknownRole()
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LoginView.CreateWindowForRole(UserRole.Unknown);
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.IsType<InvalidOperationException>(caught);
    }

    [Fact]
    public async Task DeveloperPinResetService_AutoGenerated_RemovesPlaintextPersistence_AndVerifiesLogin()
    {
        var appDataDir = Path.Combine(_tempDir, "AppData");
        Directory.CreateDirectory(appDataDir);
        var dbPath = Path.Combine(appDataDir, "fuelPro.db");
        var backupPath = Path.Combine(appDataDir, "fuelPro.db.bak");
        var reportPath = Path.Combine(_tempDir, "developer_reset_verification_report.md");
        var staleCredPath = new LocalCredentialFileService(appDataDir).GetCredentialFilePath();
        await File.WriteAllTextAsync(staleCredPath, "Username: Developer\nGenerated PIN: 000000\n");

        var options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;

        await using (var setupDb = new FuelProDbContext(options))
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Users.Add(new User
            {
                Username = "Developer",
                Role = "Developer",
                PinHash = BCrypt.Net.BCrypt.HashPassword("111111"),
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await setupDb.SaveChangesAsync();
        }

        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        var result = await DeveloperPinResetService.ExecuteAsync(
            dbPath,
            backupPath,
            reportPath,
            appDataDir,
            pinOverride: null,
            statusOutput: outWriter,
            errorOutput: errWriter);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.BackupCreated);
        Assert.True(File.Exists(backupPath));
        Assert.True(result.PasswordUpdated);
        Assert.True(result.StaleCredentialFileRemoved);
        Assert.True(result.LoginVerified);
        Assert.True(result.IsAutoGenerated);
        Assert.NotNull(result.OneTimeGeneratedPin);
        Assert.Equal(6, result.OneTimeGeneratedPin!.Length);

        // No plaintext dev_credential.txt on disk
        Assert.False(File.Exists(staleCredPath));

        // Report and status output must NEVER contain the generated PIN
        Assert.True(File.Exists(reportPath));
        var reportText = await File.ReadAllTextAsync(reportPath);
        Assert.DoesNotContain(result.OneTimeGeneratedPin, reportText);
        Assert.DoesNotContain(result.OneTimeGeneratedPin, outWriter.ToString());
        Assert.DoesNotContain(result.OneTimeGeneratedPin, errWriter.ToString());
        Assert.Contains("[REDACTED", reportText);

        // Verify login works with the one-time PIN and fails with old PIN
        await using var verifyDb = new FuelProDbContext(options);
        var auth = new AuthService(new UserRepository(verifyDb));
        Assert.False((await auth.LoginAsync("Developer", "111111")).Success);
        Assert.True((await auth.LoginAsync("Developer", result.OneTimeGeneratedPin)).Success);
    }

    [Fact]
    public async Task DeveloperPinResetService_ManualOverride_DoesNotExposePinInResultReportOrLogs()
    {
        var appDataDir = Path.Combine(_tempDir, "AppDataOverride");
        Directory.CreateDirectory(appDataDir);
        var dbPath = Path.Combine(appDataDir, "fuelPro.db");
        var backupPath = Path.Combine(appDataDir, "fuelPro.db.bak");
        var reportPath = Path.Combine(_tempDir, "override_reset_report.md");
        const string overridePin = "847291";

        var options = new DbContextOptionsBuilder<FuelProDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;

        await using (var setupDb = new FuelProDbContext(options))
        {
            await setupDb.Database.EnsureCreatedAsync();
            setupDb.Users.Add(new User
            {
                Username = "Developer",
                Role = "Developer",
                PinHash = BCrypt.Net.BCrypt.HashPassword("111111"),
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            await setupDb.SaveChangesAsync();
        }

        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        var result = await DeveloperPinResetService.ExecuteAsync(
            dbPath,
            backupPath,
            reportPath,
            appDataDir,
            pinOverride: overridePin,
            statusOutput: outWriter,
            errorOutput: errWriter);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(result.IsAutoGenerated);
        Assert.Null(result.OneTimeGeneratedPin);
        Assert.False(File.Exists(new LocalCredentialFileService(appDataDir).GetCredentialFilePath()));

        var reportText = await File.ReadAllTextAsync(reportPath);
        Assert.DoesNotContain(overridePin, reportText);
        Assert.DoesNotContain(overridePin, outWriter.ToString());
        Assert.DoesNotContain(overridePin, errWriter.ToString());

        await using var verifyDb = new FuelProDbContext(options);
        var auth = new AuthService(new UserRepository(verifyDb));
        Assert.True((await auth.LoginAsync("Developer", overridePin)).Success);
    }
}
