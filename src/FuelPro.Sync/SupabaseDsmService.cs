using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Serilog;
using FuelPro.Core.Common;
using FuelPro.Sync.Security;
using Newtonsoft.Json.Linq;

namespace FuelPro.Sync;

public class SupabaseDsmService
{
    private readonly SyncConfigService _syncConfigService;
    private readonly HttpClient _client;
    private readonly IOperatorSessionService? _operatorSessionService;
    private readonly ILogger _logger = Log.ForContext<SupabaseDsmService>();
    private readonly object _schemaCapabilityLock = new();
    private string? _processingStatusUnsupportedBaseUrl;

    public const string SubmissionEdgeFunctionName = "dsm-submission-admin";

    public SupabaseDsmService(SyncConfigService syncConfigService)
        : this(syncConfigService, SupabaseHttpClient.CreateHttpClient(TimeSpan.FromSeconds(20)))
    {
    }

    public SupabaseDsmService(
        SyncConfigService syncConfigService,
        HttpClient httpClient,
        IOperatorSessionService? operatorSessionService = null)
    {
        _syncConfigService = syncConfigService ?? throw new ArgumentNullException(nameof(syncConfigService));
        _client = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _operatorSessionService = operatorSessionService ?? syncConfigService.OperatorSessionService;
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(HttpMethod method, string endpoint, string? jsonBody = null)
    {
        var settings = await _syncConfigService.GetSettingsAsync();
        if (string.IsNullOrEmpty(settings.SupabaseUrl) || string.IsNullOrEmpty(settings.SupabaseApiKey))
        {
            throw new InvalidOperationException("Supabase credentials are not configured.");
        }

        var requestUrl = $"{settings.SupabaseUrl.TrimEnd('/')}/rest/v1/{endpoint}";
        var request = new HttpRequestMessage(method, requestUrl);

        request.Headers.Add("apikey", settings.SupabaseApiKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.SupabaseApiKey);

        if (jsonBody != null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return request;
    }

    public virtual async Task<Result<List<dynamic>>> FetchPendingSubmissionsAsync()
    {
        try
        {
            var settings = await _syncConfigService.GetSettingsAsync();
            if (string.IsNullOrEmpty(settings.StationId)) return Result<List<dynamic>>.Fail("Station ID is blank.");

            var baseUrl = settings.SupabaseUrl.TrimEnd('/');
            bool skipRecoverableQuery;
            lock (_schemaCapabilityLock)
            {
                skipRecoverableQuery = string.Equals(_processingStatusUnsupportedBaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase);
            }

            // 1. Try to fetch pending AND recoverable in-flight submissions (when schema supports ProcessingStatus)
            if (!skipRecoverableQuery)
            {
                try
                {
                    var recoverableEndpoint = $"DsmSubmissions?select=*,DsmUsers(FullName)&StationId=eq.{settings.StationId}&or=(Status.eq.Pending,ProcessingStatus.in.(Claimed,LocalProcessing,RecoveryRequired))&order=SubmittedAt.asc";
                    var req = await CreateRequestAsync(HttpMethod.Get, recoverableEndpoint);
                    var res = await _client.SendAsync(req);
                    if (res.IsSuccessStatusCode)
                    {
                        var content = await res.Content.ReadAsStringAsync();
                        var list = JsonConvert.DeserializeObject<List<dynamic>>(content) ?? new List<dynamic>();
                        return Result<List<dynamic>>.Ok(list);
                    }

                    // Fallback ONLY on schema mismatch (400 / 404); surface 429/5xx/401/403 directly
                    if (res.StatusCode != HttpStatusCode.BadRequest && res.StatusCode != HttpStatusCode.NotFound)
                    {
                        var errContent = await res.Content.ReadAsStringAsync();
                        return Result<List<dynamic>>.Fail($"Supabase request failed: {res.StatusCode} - {errContent}");
                    }

                    var schemaErr = await res.Content.ReadAsStringAsync();
                    if (schemaErr.Contains("42703", StringComparison.Ordinal)
                        || schemaErr.Contains("ProcessingStatus", StringComparison.OrdinalIgnoreCase)
                        || schemaErr.Contains("PGRST204", StringComparison.OrdinalIgnoreCase))
                    {
                        bool shouldLog;
                        lock (_schemaCapabilityLock)
                        {
                            shouldLog = !string.Equals(_processingStatusUnsupportedBaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase);
                            _processingStatusUnsupportedBaseUrl = baseUrl;
                        }
                        if (shouldLog)
                        {
                            _logger.Warning("DsmSubmissions.ProcessingStatus unavailable on {BaseUrl}; caching fallback to Status=eq.Pending for this session.", baseUrl);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to fetch with ProcessingStatus filter, falling back to Status=eq.Pending");
                }
            }

            // Fallback: Join DsmUsers to get FullName where Status is Pending
            var endpoint = $"DsmSubmissions?select=*,DsmUsers(FullName)&StationId=eq.{settings.StationId}&Status=eq.Pending&order=SubmittedAt.asc";
            var request = await CreateRequestAsync(HttpMethod.Get, endpoint);

            var response = await _client.SendAsync(request);
            var standardContent = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var list = JsonConvert.DeserializeObject<List<dynamic>>(standardContent) ?? new List<dynamic>();
                return Result<List<dynamic>>.Ok(list);
            }

            return Result<List<dynamic>>.Fail($"Supabase request failed: {response.StatusCode}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to fetch pending submissions");
            return Result<List<dynamic>>.Fail(ex.Message);
        }
    }

    public virtual async Task<Result<List<dynamic>>> FetchApprovedSubmissionsAsync()
    {
        try
        {
            var settings = await _syncConfigService.GetSettingsAsync();
            if (string.IsNullOrEmpty(settings.StationId)) return Result<List<dynamic>>.Fail("Station ID is blank.");

            var endpoint = $"DsmSubmissions?select=*,DsmUsers(FullName)&StationId=eq.{settings.StationId}&Status=eq.Approved&order=ApprovedAt.desc&limit=500";
            var request = await CreateRequestAsync(HttpMethod.Get, endpoint);

            var response = await _client.SendAsync(request);
            var content = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var list = JsonConvert.DeserializeObject<List<dynamic>>(content) ?? new List<dynamic>();
                return Result<List<dynamic>>.Ok(list);
            }

            return Result<List<dynamic>>.Fail($"Supabase request failed: {response.StatusCode}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to fetch approved submissions");
            return Result<List<dynamic>>.Fail(ex.Message);
        }
    }

    public virtual async Task<Result<List<dynamic>>> FetchSubmissionReadingsAsync(Guid submissionId)
    {
        try
        {
            var endpoint = $"DsmSubmissionReadings?SubmissionId=eq.{submissionId}&order=NozzleId.asc";
            var request = await CreateRequestAsync(HttpMethod.Get, endpoint);

            var response = await _client.SendAsync(request);
            var content = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var list = JsonConvert.DeserializeObject<List<dynamic>>(content) ?? new List<dynamic>();
                return Result<List<dynamic>>.Ok(list);
            }

            return Result<List<dynamic>>.Fail($"Failed to fetch readings: {response.StatusCode}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to fetch readings for submission {SubId}", submissionId);
            return Result<List<dynamic>>.Fail(ex.Message);
        }
    }

    public virtual async Task<Result<dynamic>> FetchSubmissionCollectionAsync(Guid submissionId)
    {
        try
        {
            var endpoint = $"DsmSubmissionCollections?SubmissionId=eq.{submissionId}&limit=1";
            var request = await CreateRequestAsync(HttpMethod.Get, endpoint);

            var response = await _client.SendAsync(request);
            var content = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var list = JsonConvert.DeserializeObject<List<dynamic>>(content);
                if (list != null && list.Count > 0)
                {
                    return Result<dynamic>.Ok(list[0]);
                }
                return Result<dynamic>.Fail("No collection details found for this submission.");
            }

            return Result<dynamic>.Fail($"Failed to fetch collection details: {response.StatusCode}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to fetch collection for submission {SubId}", submissionId);
            return Result<dynamic>.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Result structure for DSM submission claim including fencing tokens (Stage 2.3).
    /// </summary>
    public class DsmClaimResult
    {
        public bool Success { get; set; }
        public string? Code { get; set; }
        public string? Error { get; set; }
        public string? Message { get; set; }
        public string? ClaimToken { get; set; }
        public int ClaimVersion { get; set; }
    }

    /// <summary>
    /// Initiates a durable claim on a DSM submission via signed Edge Function 'dsm-submission-admin'.
    /// Enforces ECDSA P-256 device authentication, non-Tertiary check, and Manager/Developer authorization.
    /// Never falls back to direct REST table writes.
    /// </summary>
    public virtual async Task<Result<DsmClaimResult>> ClaimSubmissionWithFencingAsync(Guid submissionId, string machineId, string approvedBy, string lockId)
    {
        try
        {
            var settings = await _syncConfigService.GetSettingsAsync();
            if (settings.IsDeviceRevoked ||
                string.Equals(settings.ComputerRole, "Tertiary", StringComparison.OrdinalIgnoreCase))
            {
                var denyReason = settings.IsDeviceRevoked
                    ? (settings.DeviceRevocationReason ?? "Device access revoked by station administrator.")
                    : "Tertiary workstations operate in Read-Only mode and cannot claim DSM submissions.";
                return FailClaimResult(settings.IsDeviceRevoked ? "DEVICE_REVOKED" : "TERTIARY_READ_ONLY", denyReason);
            }

            if (string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(settings.SupabaseApiKey) ||
                string.IsNullOrWhiteSpace(settings.StationId))
            {
                return FailClaimResult("CLOUD_UNCONFIGURED", "Cloud connection and Station ID are required before claiming DSM submissions.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var effectiveMachine = !string.IsNullOrWhiteSpace(machineId) ? machineId.Trim() : settings.MachineId.Trim();
            var payload = JsonConvert.SerializeObject(new
            {
                action = "claim",
                station_id = normStation,
                machine_id = effectiveMachine,
                submission_id = submissionId,
                approved_by = (approvedBy ?? string.Empty).Trim(),
                lock_id = lockId
            });

            using var response = await EdgeFunctionTransport.PostSignedAsync(
                null,
                _client,
                _syncConfigService.IdentityProvider,
                _operatorSessionService ?? _syncConfigService.OperatorSessionService,
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                SubmissionEdgeFunctionName,
                "claim",
                normStation,
                effectiveMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var respContent = await response.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respContent);
            var code = parsed?["code"]?.ToString();
            var errorMsg = parsed?["error"]?.ToString() ?? parsed?["message"]?.ToString();
            var success = response.IsSuccessStatusCode && (parsed?["success"]?.Value<bool>() ?? false);

            if (success)
            {
                var res = new DsmClaimResult
                {
                    Success = true,
                    Code = code,
                    Message = parsed?["message"]?.ToString(),
                    ClaimToken = parsed?["claim_token"]?.ToString(),
                    ClaimVersion = parsed?["claim_version"]?.Value<int?>() ?? 0
                };
                _logger.Information("Claimed submission {SubId} via dsm-submission-admin (Version={Ver})", submissionId, res.ClaimVersion);
                return Result<DsmClaimResult>.Ok(res);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return FailClaimResult("EDGE_FUNCTION_NOT_DEPLOYED",
                    "Submission security endpoint ('dsm-submission-admin') is not deployed on Supabase yet.");
            }

            return FailClaimResult(
                code ?? $"HTTP_{(int)response.StatusCode}",
                !string.IsNullOrWhiteSpace(errorMsg) ? errorMsg : $"Claim rejected ({response.StatusCode}): {respContent}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Exception during claim for {SubId}", submissionId);
            return FailClaimResult("EXCEPTION", ex.Message);
        }
    }

    public virtual async Task<Result> ClaimSubmissionAsync(Guid submissionId, string machineId, string approvedBy, string lockId)
    {
        var res = await ClaimSubmissionWithFencingAsync(submissionId, machineId, approvedBy, lockId);
        return res.Success ? Result.Ok() : Result.Fail(res.Error ?? "Claim failed");
    }

    public virtual async Task<Result> RenewLeaseAsync(Guid submissionId, string machineId, string claimToken, int? claimVersion = null)
    {
        try
        {
            var settings = await _syncConfigService.GetSettingsAsync();
            if (settings.IsDeviceRevoked ||
                string.Equals(settings.ComputerRole, "Tertiary", StringComparison.OrdinalIgnoreCase))
            {
                return Result.Fail(settings.IsDeviceRevoked
                    ? (settings.DeviceRevocationReason ?? "Device access revoked.")
                    : "Tertiary workstations cannot renew approval leases.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var effectiveMachine = !string.IsNullOrWhiteSpace(machineId) ? machineId.Trim() : settings.MachineId.Trim();
            var payload = JsonConvert.SerializeObject(new
            {
                action = "renew",
                station_id = normStation,
                machine_id = effectiveMachine,
                submission_id = submissionId,
                claim_token = claimToken,
                claim_version = claimVersion
            });

            using var response = await EdgeFunctionTransport.PostSignedAsync(
                null,
                _client,
                _syncConfigService.IdentityProvider,
                _operatorSessionService ?? _syncConfigService.OperatorSessionService,
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                SubmissionEdgeFunctionName,
                "renew",
                normStation,
                effectiveMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var respContent = await response.Content.ReadAsStringAsync();
            var parsed = TryParseJson(respContent);
            if (response.IsSuccessStatusCode && (parsed?["success"]?.Value<bool>() ?? false))
                return Result.Ok();

            return Result.Fail(parsed?["error"]?.ToString() ?? parsed?["message"]?.ToString() ?? $"Lease renewal error ({response.StatusCode}).");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Exception during lease renewal for {SubId}", submissionId);
            return Result.Fail(ex.Message);
        }
    }

    private static Result<DsmClaimResult> FailClaimResult(string code, string error)
    {
        return new Result<DsmClaimResult>
        {
            Success = false,
            Error = error,
            Data = new DsmClaimResult
            {
                Success = false,
                Code = code,
                Error = error
            }
        };
    }

    private static JObject? TryParseJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JObject.Parse(raw); } catch { return null; }
    }

    public virtual async Task<Result> CompleteSubmissionApprovalAsync(
        Guid submissionId,
        string machineId,
        string lockId,
        string? claimToken = null,
        int? claimVersion = null)
        => await CompleteSubmissionApprovalAsync(submissionId, machineId, lockId, claimToken, claimVersion, null, null);

    public virtual async Task<Result> CompleteSubmissionApprovalAsync(
        Guid submissionId,
        string machineId,
        string lockId,
        string? claimToken,
        int? claimVersion,
        string? approvedBy,
        DateTime? approvedAt)
    {
        try
        {
            var settings = await _syncConfigService.GetSettingsAsync();
            if (settings.IsDeviceRevoked ||
                string.Equals(settings.ComputerRole, "Tertiary", StringComparison.OrdinalIgnoreCase))
            {
                return Result.Fail(settings.IsDeviceRevoked
                    ? (settings.DeviceRevocationReason ?? "Device access revoked.")
                    : "Tertiary workstations cannot complete DSM approvals.");
            }

            if (string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(settings.SupabaseApiKey) ||
                string.IsNullOrWhiteSpace(settings.StationId))
            {
                return Result.Fail("Cloud connection and Station ID are required to complete DSM approval.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var effectiveMachine = !string.IsNullOrWhiteSpace(machineId) ? machineId.Trim() : settings.MachineId.Trim();
            var payload = JsonConvert.SerializeObject(new
            {
                action = "complete",
                station_id = normStation,
                machine_id = effectiveMachine,
                submission_id = submissionId,
                lock_id = lockId,
                claim_token = claimToken,
                claim_version = claimVersion
            });

            using var response = await EdgeFunctionTransport.PostSignedAsync(
                null,
                _client,
                _syncConfigService.IdentityProvider,
                _operatorSessionService ?? _syncConfigService.OperatorSessionService,
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                SubmissionEdgeFunctionName,
                "complete",
                normStation,
                effectiveMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var errContent = await response.Content.ReadAsStringAsync();
            var parsed = TryParseJson(errContent);
            var code = parsed?["code"]?.ToString();
            var success = response.IsSuccessStatusCode && ((parsed?["success"]?.Value<bool>() ?? false) || code == "ALREADY_COMPLETED_SAME_CLAIM");
            if (success)
            {
                _logger.Information("Completed approval for submission {SubId} via dsm-submission-admin (Code={Code}).", submissionId, code);
                return Result.Ok();
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return Result.Fail("Submission security endpoint ('dsm-submission-admin') is not deployed on Supabase yet.");
            }

            return Result.Fail(parsed?["error"]?.ToString() ?? parsed?["message"]?.ToString() ?? $"Completion failed ({response.StatusCode}): {errContent}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Exception completing approval for {SubId}", submissionId);
            return Result.Fail(ex.Message);
        }
    }

    public virtual Task<Result> ApproveSubmissionAsync(Guid submissionId, string approvedBy, string lockId)
        => ApproveSubmissionAsync(submissionId, approvedBy, lockId, null);

    public virtual async Task<Result> ApproveSubmissionAsync(Guid submissionId, string approvedBy, string lockId, DateTime? approvedAt)
    {
        var settings = await _syncConfigService.GetSettingsAsync();
        var machineId = !string.IsNullOrEmpty(settings.MachineId) ? settings.MachineId : Environment.MachineName;

        var claimResult = await ClaimSubmissionWithFencingAsync(submissionId, machineId, approvedBy, lockId);
        if (!claimResult.Success || claimResult.Data == null)
            return Result.Fail(claimResult.Error ?? "Claim failed");

        return await CompleteSubmissionApprovalAsync(
            submissionId,
            machineId,
            lockId,
            claimResult.Data.ClaimToken,
            claimResult.Data.ClaimVersion,
            approvedBy,
            approvedAt);
    }

    public virtual async Task<Result> RejectSubmissionAsync(Guid submissionId, string reason)
    {
        try
        {
            var settings = await _syncConfigService.GetSettingsAsync();
            if (settings.IsDeviceRevoked ||
                string.Equals(settings.ComputerRole, "Tertiary", StringComparison.OrdinalIgnoreCase))
            {
                var denyReason = settings.IsDeviceRevoked
                    ? (settings.DeviceRevocationReason ?? "Device access revoked by station administrator.")
                    : "Tertiary workstations operate in Read-Only mode and cannot reject DSM submissions.";
                return Result.Fail(denyReason);
            }

            if (string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
                string.IsNullOrWhiteSpace(settings.SupabaseApiKey) ||
                string.IsNullOrWhiteSpace(settings.StationId))
            {
                return Result.Fail("Cloud connection and Station ID are required to reject DSM submissions.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var effectiveMachine = settings.MachineId.Trim();
            var payload = JsonConvert.SerializeObject(new
            {
                action = "reject",
                station_id = normStation,
                machine_id = effectiveMachine,
                submission_id = submissionId,
                reason = reason
            });

            using var response = await EdgeFunctionTransport.PostSignedAsync(
                null,
                _client,
                _syncConfigService.IdentityProvider,
                _operatorSessionService ?? _syncConfigService.OperatorSessionService,
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                SubmissionEdgeFunctionName,
                "reject",
                normStation,
                effectiveMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var content = await response.Content.ReadAsStringAsync();
            var parsed = TryParseJson(content);

            if (response.IsSuccessStatusCode && (parsed?["success"]?.Value<bool>() ?? false))
            {
                _logger.Information("Successfully rejected submission {SubId} via dsm-submission-admin.", submissionId);
                return Result.Ok();
            }

            return Result.Fail(parsed?["error"]?.ToString() ?? parsed?["message"]?.ToString() ?? $"Submission reject error ({response.StatusCode}): {content}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Exception during rejection for {SubId}", submissionId);
            return Result.Fail(ex.Message);
        }
    }

    public virtual async Task<Result> ResetSubmissionToPendingAsync(Guid submissionId)
    {
        try
        {
            var settings = await _syncConfigService.GetSettingsAsync();
            if (settings.IsDeviceRevoked ||
                string.Equals(settings.ComputerRole, "Tertiary", StringComparison.OrdinalIgnoreCase))
            {
                return Result.Fail("Workstation is not authorized to reset DSM submissions.");
            }

            var normStation = settings.StationId.Trim().ToUpperInvariant();
            var effectiveMachine = settings.MachineId.Trim();
            var payload = JsonConvert.SerializeObject(new
            {
                action = "reset_pending",
                station_id = normStation,
                machine_id = effectiveMachine,
                submission_id = submissionId
            });

            using var response = await EdgeFunctionTransport.PostSignedAsync(
                null,
                _client,
                _syncConfigService.IdentityProvider,
                _operatorSessionService ?? _syncConfigService.OperatorSessionService,
                settings.SupabaseUrl,
                settings.SupabaseApiKey,
                SubmissionEdgeFunctionName,
                "reset_pending",
                normStation,
                effectiveMachine,
                payload,
                preferDeveloperJwt: true,
                includeDeviceSignature: true);

            var content = await response.Content.ReadAsStringAsync();
            var parsed = TryParseJson(content);

            if (response.IsSuccessStatusCode && (parsed?["success"]?.Value<bool>() ?? false))
            {
                _logger.Information("Successfully reset submission {SubId} to Pending via dsm-submission-admin.", submissionId);
                return Result.Ok();
            }

            return Result.Fail(parsed?["error"]?.ToString() ?? parsed?["message"]?.ToString() ?? $"Reset submission error ({response.StatusCode}): {content}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Exception during status reset for {SubId}", submissionId);
            return Result.Fail(ex.Message);
        }
    }


    public virtual async Task<Result> SendNotificationAsync(string stationId, string userId, string role, string message)
    {
        try
        {
            var payload = new
            {
                StationId = stationId,
                UserId = userId,
                Role = role,
                Message = message,
                IsRead = false
            };

            var json = JsonConvert.SerializeObject(payload);
            var request = await CreateRequestAsync(HttpMethod.Post, "DsmNotifications", json);

            var response = await _client.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                return Result.Ok();
            }

            var err = await response.Content.ReadAsStringAsync();
            return Result.Fail($"Failed to send notification: {err}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to send notification to {Role} {User}", role, userId);
            return Result.Fail(ex.Message);
        }
    }

    // ── Pump Nozzle Configuration ────────────────────────────────────────────

    /// <summary>
    /// Fetches all PumpNozzleConfig entries for a station from Supabase.
    /// </summary>
    public async Task<Result<List<PumpNozzleConfigDto>>> FetchPumpNozzleConfigAsync(string stationId)
    {
        try
        {
            var endpoint = $"PumpNozzleConfig?StationId=eq.{stationId}&order=PumpId.asc,SortOrder.asc";
            var request = await CreateRequestAsync(HttpMethod.Get, endpoint);

            var response = await _client.SendAsync(request);
            var content = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var list = JsonConvert.DeserializeObject<List<PumpNozzleConfigDto>>(content) ?? new List<PumpNozzleConfigDto>();
                return Result<List<PumpNozzleConfigDto>>.Ok(list);
            }

            return Result<List<PumpNozzleConfigDto>>.Fail($"Supabase request failed ({response.StatusCode}): {content}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to fetch PumpNozzleConfig for station {StationId}", stationId);
            return Result<List<PumpNozzleConfigDto>>.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Upserts a list of nozzle configs for a pump (replaces entire pump config).
    /// </summary>
    public async Task<Result> SavePumpNozzleConfigAsync(string stationId, int pumpId, List<(int NozzleId, string FuelType, int SortOrder)> nozzles)
    {
        try
        {
            var settings = await _syncConfigService.GetSettingsAsync();

            // 1. Delete existing config for this pump
            var delEndpoint = $"PumpNozzleConfig?StationId=eq.{stationId}&PumpId=eq.{pumpId}";
            var delRequest = await CreateRequestAsync(HttpMethod.Delete, delEndpoint);
            await _client.SendAsync(delRequest);

            if (nozzles.Count == 0) return Result.Ok();

            // 2. Insert new config
            var payload = nozzles.Select(n => new
            {
                StationId = stationId,
                PumpId = pumpId,
                NozzleId = n.NozzleId,
                FuelType = n.FuelType,
                IsActive = true,
                SortOrder = n.SortOrder
            }).ToList();

            var json = JsonConvert.SerializeObject(payload);
            var insRequest = await CreateRequestAsync(HttpMethod.Post, "PumpNozzleConfig", json);
            insRequest.Headers.Add("Prefer", "resolution=merge-duplicates");

            var response = await _client.SendAsync(insRequest);
            if (response.IsSuccessStatusCode)
            {
                _logger.Information("Saved PumpNozzleConfig for Pump {PumpId} with {Count} nozzles.", pumpId, nozzles.Count);
                return Result.Ok();
            }

            var error = await response.Content.ReadAsStringAsync();
            return Result.Fail($"Failed to save nozzle config: {response.StatusCode} — {error}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Exception saving PumpNozzleConfig for Pump {PumpId}", pumpId);
            return Result.Fail(ex.Message);
        }
    }
}

public class PumpNozzleConfigDto
{
    public long Id { get; set; }
    public string StationId { get; set; } = string.Empty;
    public int PumpId { get; set; }
    public int NozzleId { get; set; }
    public string FuelType { get; set; } = "MS-I";
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}
