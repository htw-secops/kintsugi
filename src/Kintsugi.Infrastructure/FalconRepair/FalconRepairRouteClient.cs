using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.FalconRepair;
using Kintsugi.Infrastructure.SecurityAgentInstall;

namespace Kintsugi.Infrastructure.FalconRepair;

/// <summary>
/// The Falcon calls of the CrowdStrike repair route (IP-1342), with the same token handling as every Falcon client here. It needs the
/// API client to hold <b>Host groups: Write</b> and <b>Sensor update policies: Write</b>; a 403 says which, in words
/// (<see cref="FalconScopeMissingException"/>).
/// </summary>
/// <remarks>
/// <para><b>Only what the route made.</b> The delete calls take the name the route gave the object, read the object first, and refuse
/// when Falcon says it is called anything else: a wrong stored id can never delete somebody's own policy or group. Nothing here edits
/// an existing policy or group, and the one change to something already there is the precedence order, which puts the temporary policy
/// first and keeps every other policy in the order Falcon listed it.</para>
/// <para><b>Not confirmed against a live tenant.</b> The paths, bodies and field names (<c>build</c>, <c>uninstall_protection</c>,
/// <c>device_policies.sensor_update</c>) are from Falcon's documentation; the tests use synthetic answers. Nothing in the build ran
/// against the real tenant.</para>
/// </remarks>
public class FalconRepairRouteClient : IFalconRepairRouteClient
{
    private const string Groups = "/devices/entities/host-groups/v1";
    private const string GroupActions = "/devices/entities/host-group-actions/v1";
    private const string Policies = "/policy/entities/sensor-update/v2";
    private const string PolicyActions = "/policy/entities/sensor-update-actions/v1";
    private const string Precedence = "/policy/entities/sensor-update-precedence/v1";
    private const string PolicyCombined = "/policy/combined/sensor-update/v2";
    private const string Devices = "/devices/entities/devices/v2";

    private readonly HttpClient _http;
    private readonly IFalconSettingsRepository _settings;
    private Uri? _root;
    private string? _token;

    public FalconRepairRouteClient(HttpClient http, IFalconSettingsRepository settings)
    {
        _http = http;
        _settings = settings;
    }

    public async Task<string> CreateStaticHostGroupAsync(string name, CancellationToken cancellationToken)
    {
        var body = new { resources = new[] { new { name, description = "Temporary: Kintsugi's CrowdStrike repair route. Holds one PC and is deleted when the route ends.", group_type = "static", assignment_rule = "" } } };
        using var answer = await SendAsync(HttpMethod.Post, Groups, body, "Host groups: Write", cancellationToken);
        return FirstId(answer) ?? throw new ExternalServiceException("Falcon created the host group but returned no id.");
    }

    public async Task AddHostToGroupAsync(string groupId, string deviceId, CancellationToken cancellationToken)
    {
        var body = new
        {
            action_parameters = new[] { new { name = "filter", value = $"(device_id:['{Safe(deviceId)}'])" } },
            ids = new[] { groupId },
        };
        (await SendAsync(HttpMethod.Post, $"{GroupActions}?action_name=add-hosts", body, "Host groups: Write", cancellationToken)).Dispose();
    }

    public async Task<string> CreateUninstallProtectionOffPolicyAsync(string name, string sensorVersion, CancellationToken cancellationToken)
    {
        var body = new
        {
            resources = new[]
            {
                new
                {
                    name,
                    description = "Temporary: Kintsugi's CrowdStrike repair route. Applies to one PC and is deleted when the route ends.",
                    platform_name = "Windows",
                    settings = new { build = SensorBuild(sensorVersion), uninstall_protection = "DISABLED" },
                },
            },
        };
        using var answer = await SendAsync(HttpMethod.Post, Policies, body, "Sensor update policies: Write", cancellationToken);
        return FirstId(answer) ?? throw new ExternalServiceException("Falcon created the sensor update policy but returned no id.");
    }

    public async Task AssignGroupToPolicyAsync(string policyId, string groupId, CancellationToken cancellationToken)
    {
        (await SendAsync(HttpMethod.Post, $"{PolicyActions}?action_name=add-host-group",
            new { action_parameters = new[] { new { name = "group_id", value = groupId } }, ids = new[] { policyId } }, "Sensor update policies: Write", cancellationToken)).Dispose();
        (await SendAsync(HttpMethod.Post, $"{PolicyActions}?action_name=enable", new { ids = new[] { policyId } }, "Sensor update policies: Write", cancellationToken)).Dispose();
    }

    public async Task SetPolicyFirstInPrecedenceAsync(string policyId, CancellationToken cancellationToken)
    {
        var before = await ListWindowsPoliciesAsync(cancellationToken);
        var others = before.Where(p => p != policyId).ToList();
        // Nothing is changed unless Falcon's list really is in precedence order: every other policy keeps the place it has only if it is.
        var expected = new[] { policyId }.Concat(others).ToList();
        (await SendAsync(HttpMethod.Patch, Precedence, new { ids = expected, platform_name = "Windows" }, "Sensor update policies: Write", cancellationToken)).Dispose();
        var after = await ListWindowsPoliciesAsync(cancellationToken);
        if (!after.SequenceEqual(expected))
        {
            throw new FalconPrecedenceException("Falcon's Windows sensor update order is not what the route set after the change, so the route stops and cleans up.");
        }
    }

    /// <summary>The ids of the Windows sensor update policies in precedence order, **without the platform default**, which cannot be
    /// part of a precedence change. Refuses (<see cref="FalconPrecedenceException"/>) a list whose <c>precedence</c> numbers are missing or not
    /// ascending, because then Falcon did not sort it and writing it back would reorder other devices' policies.</summary>
    private async Task<List<string>> ListWindowsPoliciesAsync(CancellationToken cancellationToken)
    {
        using var listed = await SendAsync(HttpMethod.Get, $"{PolicyCombined}?filter={Uri.EscapeDataString("platform_name:'Windows'")}&sort=precedence.asc&limit=500", null, "Sensor update policies: Write", cancellationToken);
        return OrderedPolicyIds(listed.RootElement);
    }

    internal static List<string> OrderedPolicyIds(JsonElement answer)
    {
        var ids = new List<string>();
        long last = long.MinValue;
        if (answer.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
        {
            foreach (var policy in resources.EnumerateArray())
            {
                if (policy.TryGetProperty("platform_default", out var isDefault) && isDefault.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                if (!policy.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                    || !policy.TryGetProperty("precedence", out var precedence) || !precedence.TryGetInt64(out var rank) || rank < last)
                {
                    throw new FalconPrecedenceException("Falcon's list of Windows sensor update policies has no usable precedence order, so nothing was reordered.");
                }

                last = rank;
                ids.Add(id.GetString()!);
            }
        }

        return ids;
    }

    public async Task<FalconDevicePolicy?> GetDevicePolicyAsync(string deviceId, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(HttpMethod.Get, $"{Devices}?ids={Uri.EscapeDataString(deviceId)}", null, "Hosts: Read", cancellationToken);
        return ReadDevicePolicy(answer.RootElement);
    }

    public async Task DeletePolicyAsync(string policyId, string expectedName, CancellationToken cancellationToken)
    {
        using var found = await SendAsync(HttpMethod.Get, $"{Policies}?ids={Uri.EscapeDataString(policyId)}", null, "Sensor update policies: Write", cancellationToken, allowNotFound: true);
        if (found is null || FirstResource(found) is not { } resource)
        {
            return; // already gone
        }

        RefuseUnlessOurs(resource, expectedName, "sensor update policy");
        (await SendAsync(HttpMethod.Post, $"{PolicyActions}?action_name=disable", new { ids = new[] { policyId } }, "Sensor update policies: Write", cancellationToken)).Dispose();
        (await SendAsync(HttpMethod.Delete, $"/policy/entities/sensor-update/v1?ids={Uri.EscapeDataString(policyId)}", null, "Sensor update policies: Write", cancellationToken, allowNotFound: true))?.Dispose();
    }

    public async Task DeleteHostGroupAsync(string groupId, string expectedName, CancellationToken cancellationToken)
    {
        using var found = await SendAsync(HttpMethod.Get, $"{Groups}?ids={Uri.EscapeDataString(groupId)}", null, "Host groups: Write", cancellationToken, allowNotFound: true);
        if (found is null || FirstResource(found) is not { } resource)
        {
            return;
        }

        RefuseUnlessOurs(resource, expectedName, "host group");
        (await SendAsync(HttpMethod.Delete, $"{Groups}?ids={Uri.EscapeDataString(groupId)}", null, "Host groups: Write", cancellationToken, allowNotFound: true))?.Dispose();
    }

    /// <summary>The guard behind "Kintsugi may change only the Falcon objects it made".</summary>
    internal static void RefuseUnlessOurs(JsonElement resource, string expectedName, string what)
    {
        var name = resource.ValueKind == JsonValueKind.Object && resource.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        if (!string.Equals(name, expectedName, StringComparison.Ordinal))
        {
            throw new ExternalServiceException($"Falcon's {what} with the stored id is not called what Kintsugi named it, so it was left alone.");
        }
    }

    /// <summary>The sensor build a sensor update policy names, from the version the sensor reports: <c>7.18.17106.0</c> and <c>7.18.17106</c> are build
    /// <c>17106</c>, and a bare number is itself. **Not confirmed against a tenant**: Falcon's documentation names the policy setting <c>build</c> and
    /// shows values such as <c>20008|n-1|tagged|1</c>; whether a bare number is accepted is for the first real run. Anything else is refused
    /// (<see cref="FalconRepairFatalException"/>) rather than sent.</summary>
    internal static string SensorBuild(string reported)
    {
        var text = reported.Trim();
        var parts = text.Split('.');
        if (parts.Length is 3 or 4 && parts.All(p => p.Length > 0 && p.All(char.IsDigit)))
        {
            return parts[2];
        }

        return text.Length > 0 && text.All(char.IsDigit) ? text : throw new FalconRepairFatalException($"Kintsugi cannot tell the sensor build from the version \"{(text.Length > 40 ? text[..40] : text)}\", so nothing was changed in Falcon.");
    }

    internal static FalconDevicePolicy? ReadDevicePolicy(JsonElement answer)
    {
        if (!answer.TryGetProperty("resources", out var resources) || resources.ValueKind != JsonValueKind.Array || resources.GetArrayLength() == 0
            || !resources[0].TryGetProperty("device_policies", out var policies) || !policies.TryGetProperty("sensor_update", out var update))
        {
            return null;
        }

        string? Text(string field) => update.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var applied = update.TryGetProperty("applied", out var a) && a.ValueKind == JsonValueKind.True;
        return new FalconDevicePolicy(Text("policy_id"), applied, Text("uninstall_protection"));
    }

    private static string Safe(string id) => id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ? id : throw new ExternalServiceException("The Falcon device id has an unexpected shape, so nothing was sent.");

    private static string? FirstId(JsonDocument answer) => Resources(answer).FirstOrDefault();

    private static IEnumerable<string> Resources(JsonDocument answer) =>
        answer.RootElement.TryGetProperty("resources", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var id) ? id.GetString() : null).OfType<string>()
            : [];

    private static JsonElement? FirstResource(JsonDocument answer) =>
        answer.RootElement.TryGetProperty("resources", out var r) && r.ValueKind == JsonValueKind.Array && r.GetArrayLength() > 0 ? r[0] : null;

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, string scope, CancellationToken ct) =>
        (await SendAsync(method, path, body, scope, ct, allowNotFound: false))!;

    private async Task<JsonDocument?> SendAsync(HttpMethod method, string path, object? body, string scope, CancellationToken ct, bool allowNotFound)
    {
        try
        {
            _root ??= await FalconApi.RootAsync(_settings, ct);
            _token ??= await FalconApi.TokenAsync(_http, _settings, _root, ct);
            using var request = new HttpRequestMessage(method, new Uri(_root, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            if (body is not null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            }

            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new FalconScopeMissingException(scope);
            }

            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ExternalServiceException(FalconApi.Describe(response.StatusCode, "Falcon refused the repair route's request"));
            }

            return JsonDocument.Parse(await FalconApi.ReadBodyAsync(response, ct));
        }
        catch (HttpRequestException ex)
        {
            throw new ExternalServiceException($"Falcon could not be reached ({ex.HttpRequestError}).");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient's own timeout, not a shutdown: an ordinary Falcon failure, which the route retries. Left as it was it was neither an
            // ExternalServiceException nor the caller's cancellation, and escaped every handler (IP-1342 re-review).
            throw new ExternalServiceException("Falcon did not answer in time.");
        }
        catch (JsonException)
        {
            throw new ExternalServiceException("Falcon answered with something that is not the expected JSON.");
        }
    }
}
