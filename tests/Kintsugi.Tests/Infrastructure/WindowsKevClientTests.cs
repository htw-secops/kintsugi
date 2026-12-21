using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Infrastructure.Vulnerabilities;
using Microsoft.Extensions.Caching.Memory;

namespace Kintsugi.Tests.Infrastructure;

public sealed partial class WindowsKevClientTests
{
    private const string Subject = "windows_11_26h2";
    private const string Cve = "CVE-2026-10001";
    private const string Other = "CVE-2026-10002";
    private const string Fixed = "10.0.26300.10248";
    private const string FrameworkCve = "CVE-2026-142748";
    private const string FrameworkBuild = "2.0.50727.9192 AND 4.8.9366.0";
    private const string FrameworkTitle = "2026-12 .NET Framework Security Update (KB5137282)";
    private static readonly string[] SharedFramework = ["12079-21985", "12079-21986", "12079-12436"];
    private const string Url = "https://api.msrc.microsoft.com/cvrf/v3.0/cvrf/";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] Desktop = ["21945", "21946"];
    private static readonly string[] Server = ["12436", "12437"];
    private static readonly string[] Client24 = ["12389", "12390"];

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Stub(Func<string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<string> Documents { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("application/json", request.Headers.Accept.ToString());
            var url = request.RequestUri!.AbsoluteUri;
            Assert.StartsWith(Url, url);
            var document = url[Url.Length..];
            Assert.Matches(@"\A[0-9]{4}-[A-Z][a-z]{2}\z", document);
            Documents.Add(document);
            return Task.FromResult(reply(document));
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    // Deliberately misleading CPE revisions. The fix comes from the requested CVE's vendor
    // remediation, joined by product ID. Names, casing and update subtypes follow MSRC v3.
    private static string Document(params object[] rows) => JsonSerializer.Serialize(new
    {
        ProductTree = new
        {
            FullProductName = new object[]
            {
                new { ProductID = "21945", Value = "Windows 11 Version 26H2 for ARM64-based Systems", CPE = "cpe:2.3:a:microsoft:windows_11:*:*:*:*:*:*:*:*" },
                new { ProductID = "21946", Value = "Windows 11 version 26H2 for x64-based Systems", CPE = "cpe:2.3:o:microsoft:windows_11_26H2:10.0.26300.1:*:*:*:*:*:x64:*" },
                new { ProductID = "12389", Value = "Windows 11 Version 24H2 for ARM64-based Systems" },
                new { ProductID = "12390", Value = "Windows 11 Version 24H2 for x64-based Systems" },
                new { ProductID = "12436", Value = "Windows Server 2025" },
                new { ProductID = "12437", Value = "Windows Server 2025 (Server Core installation)" },
                new { ProductID = "12097", Value = "Windows 10 Version 22H2 for x64-based Systems" },
                new { ProductID = "12098", Value = "Windows 10 Version 22H2 for ARM64-based Systems" },
                new { ProductID = "12099", Value = "Windows 10 Version 22H2 for 32-bit Systems" },
                new { ProductID = "12079-21985", Value = "Microsoft .NET Framework 3.5 AND 4.8.1 on Windows 11 version 24H2" },
                new { ProductID = "12079-21986", Value = "Microsoft .NET Framework 3.5 AND 4.8.1 on Windows 11 version 25H2" },
                new { ProductID = "12079-12436", Value = "Microsoft .NET Framework 3.5 AND 4.8.1 on Windows Server 2025" },
                new { ProductID = "12079-21989", Value = "Microsoft .NET Framework 3.5 AND 4.8.1 on Windows 11 version 26H2" },
                new { ProductID = "12079-21984", Value = "Microsoft .NET Framework 3.5 AND 4.8.1 on Windows 10 version 22H2" },
                new { ProductID = "11676-21984", Value = "Microsoft .NET Framework 3.5 AND 4.8 on Windows 10 version 22H2" },
                new { ProductID = "11723-10816", Value = "Microsoft .NET Framework 3.5 AND 4.6.2/4.7/4.7.1/4.7.2 on Windows Server 2016" },
                new { ProductID = "12078-21987", Value = "Microsoft .NET Framework 4.8.1 on Windows 11 version 26H1" },
                new { ProductID = "office", Value = "Microsoft Office 2019" },
                new { ProductID = "edge", Value = "Microsoft Edge (Chromium-based)" },
                new { ProductID = "edge-es", Value = "Microsoft Edge (Chromium-based) Extended Stable" }
            }
        },
        Vulnerability = rows
    });

    private static object Fix(string? version = Fixed, string? kb = "5135566", string[]? ids = null,
        bool hotpatch = false, int type = 2, string? subType = "Security Update") => new
    {
        Type = type, ProductID = ids ?? Desktop, FixedBuild = version, Description = new { Value = kb },
        SubType = hotpatch ? "Security Hotpatch Update" : subType
    };

    private static object Advisory(string cve = Cve, object[]? fixes = null, string[]? ids = null,
        string component = "Windows Kernel", string? title = null, int status = 3) => new
    {
        CVE = cve,
        Title = new { Value = title ?? component + " Elevation of Privilege Vulnerability" },
        Notes = new[] { new { Type = 7, Title = component, Value = component } },
        ProductStatuses = new[] { new { Type = status, ProductID = ids ?? Desktop } },
        Remediations = fixes ?? new[] { Fix() }
    };

    private static object FrameworkAdvisory(object[]? fixes = null, string[]? ids = null,
        int status = 3, string cve = FrameworkCve) =>
        Advisory(cve, fixes ?? [Fix(FrameworkBuild, "5137282", ids ?? SharedFramework)], ids ?? SharedFramework,
            ".NET Framework", ".NET Framework Remote Code Execution Vulnerability", status);

    private static async Task<WindowsKevEvidence> Read(string body, params string[] ids)
    {
        var stub = new Stub(_ => Json(body));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        return await client.ReadAsync(ids.ToDictionary(id => id, _ => Now), CancellationToken.None);
    }

    [Theory]
    [InlineData("10.0.26300.9999", true)]
    [InlineData("10.0.26300.10184", true)]
    [InlineData("10.0.26300.10185", null)]
    [InlineData("10.0.26300.10247", null)]
    [InlineData(Fixed, false)]
    [InlineData("10.0.26300.12000", false)]
    public async Task ComparesNumericRevisionsAcrossAllChannels(string version, bool? expected)
    {
        var body = Document(Advisory(fixes: [Fix("10.0.26300.10185", "5135659", hotpatch: true), Fix()]));
        var evidence = await Read(body, Cve);
        Assert.True(evidence.Complete);
        var decision = Assert.Single(evidence.Evaluate(Subject, version));
        Assert.Equal(expected, decision.Affected);
        if (expected == null)
        {
            Assert.NotNull(decision.Reason);
            Assert.Null(decision.Kb);
        }
        else
        {
            Assert.Equal(Fixed, decision.FixedVersion);
            Assert.Equal("KB5135566", decision.Kb);
        }
    }

    [Fact]
    public async Task JoinsByProductEvenWhenTheServerAndClientShareABuild()
    {
        var body = Document(
            Advisory(ids: [.. Server, .. Client24], fixes:
                [Fix("10.0.26100.34029", "KB5135001", Server), Fix("10.0.26100.10248", ids: Client24)]),
            Advisory(Other, [Fix("10.0.26100.34029", ids: Server)], Server));
        var evidence = await Read(body, Cve, Other);
        var client = evidence.Evaluate("windows_11_24h2", "10.0.26100.15000");
        Assert.False(client[0].Affected);
        Assert.Equal("10.0.26100.10248", client[0].FixedVersion);
        Assert.Null(client[1].Affected);
        Assert.Null(client[1].Kb);
        var server = evidence.Evaluate("windows_server_2025", "10.0.26100.15000");
        Assert.All(server, d => Assert.True(d.Affected));
        Assert.Equal("KB5135001", server[0].Kb);
    }

    [Fact]
    public async Task FrameworkOffersJoinTheExactDecemberCvrfReleaseAndKbWithoutUsingWindowsBuilds()
    {
        // Subset of the public 2026-Dec CVRF row for CVE-2026-142748. Type 3 also references the KB.
        var body = Document(FrameworkAdvisory([
            Fix(FrameworkBuild, "5137282", SharedFramework),
            Fix(null, null, SharedFramework, type: 3, subType: "5137282"),
            Fix("2.0.50727.9192 AND 4.8.10011.0", "5137299", ["12079-21989"]),
            Fix("2.0.50727.8990 AND 4.7.4152.0", "5134786", ["11723-10816"]),
            Fix("4.8.9366.0", "5137297", ["12078-21987"])
        ], [.. SharedFramework, "12079-21989", "11723-10816", "12078-21987"]));
        var evidence = await Read(body, FrameworkCve);
        Assert.True(evidence.Complete);
        foreach (var subject in new[] { "windows_11_24h2", "windows_11_25h2", "windows_server_2025" })
        {
            var match = Assert.Single(evidence.EvaluateFrameworkOffer(subject, FrameworkTitle));
            Assert.Equal(new WindowsKevDecision(FrameworkCve, true, Kb: "KB5137282"), match);
            var buildOnly = Assert.Single(evidence.Evaluate(subject, "10.0.26100.99999", iisPresent: true));
            Assert.Null(buildOnly.Affected);
            Assert.Null(buildOnly.FixedVersion);
            Assert.Null(buildOnly.Kb);
        }
        Assert.Empty(evidence.EvaluateFrameworkOffer(Subject, FrameworkTitle));
        Assert.Empty(evidence.EvaluateFrameworkOffer("windows_11", FrameworkTitle));
        Assert.Empty(evidence.EvaluateFrameworkOffer("windows_server_2022", FrameworkTitle));
        Assert.Equal("KB5137299", Assert.Single(evidence.EvaluateFrameworkOffer(Subject,
            FrameworkTitle.Replace("5137282", "5137299"))).Kb);
        Assert.Single(evidence.EvaluateFrameworkOffer("windows_server_2016", FrameworkTitle.Replace("5137282", "5134786")));
        Assert.Single(evidence.EvaluateFrameworkOffer("windows_11_26h1", FrameworkTitle.Replace("5137282", "5137297")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("KB5137282")]
    [InlineData("2026-12 Security Update (KB5137282)")]
    [InlineData("2026-12 .NET Security Update (KB5137282)")]
    [InlineData("2026-12 .NET Framework Preview Security Update (KB5137282)")]
    [InlineData("2026-12 .NET Framework Security Hotpatch Update (KB5137282)")]
    [InlineData("2026-12 .NET Framework Security Update (KB51372820)")]
    [InlineData("2026-12 .NET Framework Security Update (KB5137282) (KB5137299)")]
    [InlineData("2026-11 .NET Framework Security Update (KB5137282)")]
    [InlineData("installed: " + FrameworkTitle)]
    [InlineData(FrameworkTitle + " failed")]
    public async Task RequiresAnExplicitFrameworkSecurityOffer(string title)
    {
        var evidence = await Read(Document(FrameworkAdvisory()), FrameworkCve);
        Assert.Empty(evidence.EvaluateFrameworkOffer("windows_11_24h2", title));
    }

    [Fact]
    public async Task OnlyRequestedFrameworkAdvisoriesCanMatchEvenWhenAnotherProductSharesTheKb()
    {
        var body = Document(FrameworkAdvisory(), FrameworkAdvisory(cve: Other),
            Advisory(fixes: [Fix("10.0.26100.10248", "5137282", Client24)], ids: Client24));
        var evidence = await Read(body, Cve, FrameworkCve);
        var offered = Assert.Single(evidence.EvaluateFrameworkOffer("WINDOWS_11_24H2", FrameworkTitle.ToLowerInvariant()));
        Assert.Equal(FrameworkCve, offered.Cve);
        var both = await Read(body, FrameworkCve, Other);
        Assert.Equal(new[] { Other, FrameworkCve },
            both.EvaluateFrameworkOffer("windows_11_24h2", FrameworkTitle).Select(d => d.Cve));
    }

    [Fact]
    public async Task AFrameworkKbMustIdentifyASingleProductForThatRelease()
    {
        string[] ids = ["11676-21984", "12079-21984"];
        var distinct = await Read(Document(FrameworkAdvisory([
            Fix("2.0.50727.9192 AND 4.8.4813.0", "5137288", [ids[0]]),
            Fix(FrameworkBuild, "KB5137285", [ids[1]])], ids)), FrameworkCve);
        const string subject = "windows_10_22h2";
        var title = FrameworkTitle.Replace("5137282", "5137285");
        Assert.Equal("KB5137285", Assert.Single(distinct.EvaluateFrameworkOffer(subject, title)).Kb);
        var ambiguous = await Read(Document(FrameworkAdvisory([Fix(FrameworkBuild, "5137285", ids)], ids)), FrameworkCve);
        Assert.Empty(ambiguous.EvaluateFrameworkOffer(subject, title));
        Assert.Null(Assert.Single(ambiguous.Evaluate(subject, "10.0.19045.7942")).Affected);
    }

    [Fact]
    public async Task KnownFrameworkCollisionAffectsOnlyItsOwnReleaseButAnUnknownReleaseBlocksTheKb()
    {
        string[] ids = ["12079-21984", "11676-21984", "12079-21985"];
        var body = Document(FrameworkAdvisory([Fix(FrameworkBuild, "5137282", ids)], ids));
        var evidence = await Read(body, FrameworkCve);
        Assert.False(evidence.Complete);
        Assert.Empty(evidence.EvaluateFrameworkOffer("windows_10_22h2", FrameworkTitle));
        Assert.Single(evidence.EvaluateFrameworkOffer("windows_11_24h2", FrameworkTitle));
        var unknown = await Read(body.Replace("4.8 on Windows 10 version 22H2", "4.8 on an unknown release"), FrameworkCve);
        Assert.Empty(unknown.EvaluateFrameworkOffer("windows_11_24h2", FrameworkTitle));
    }

    [Fact]
    public async Task AnIncompleteFrameworkReleaseDoesNotEraseAnIndependentFix()
    {
        var body = Document(FrameworkAdvisory([
            Fix(FrameworkBuild, "5137282", SharedFramework),
            Fix(FrameworkBuild, "5137299", ["12079-21989"], hotpatch: true)
        ], [.. SharedFramework, "12079-21989"]));
        var evidence = await Read(body, FrameworkCve);
        Assert.False(evidence.Complete);
        Assert.Equal(1, evidence.UnresolvedCount);
        Assert.Single(evidence.EvaluateFrameworkOffer("windows_11_24h2", FrameworkTitle));
        Assert.Empty(evidence.EvaluateFrameworkOffer(Subject, FrameworkTitle.Replace("5137282", "5137299")));
    }

    [Fact]
    public async Task UnknownOrCompetingFrameworkFixesNeverProveApplicability()
    {
        var valid = Fix(FrameworkBuild, "5137282", SharedFramework);
        foreach (var advisory in new[]
        {
            FrameworkAdvisory([]),
            FrameworkAdvisory(status: 4),
            FrameworkAdvisory([Fix(FrameworkBuild, "5137282", SharedFramework, type: 3)]),
            FrameworkAdvisory([Fix(FrameworkBuild, "5137282", SharedFramework, hotpatch: true)]),
            FrameworkAdvisory([Fix(FrameworkBuild, "5137282", SharedFramework, subType: null)]),
            FrameworkAdvisory([Fix(FrameworkBuild, "5137282", SharedFramework, subType: "Preview")]),
            FrameworkAdvisory([Fix(FrameworkBuild, "5137282 additional text", SharedFramework)]),
            FrameworkAdvisory([Fix(FrameworkBuild, "5137282", Client24)]),
            FrameworkAdvisory([valid, Fix(FrameworkBuild, "5137299", SharedFramework)]),
            FrameworkAdvisory([valid, Fix(FrameworkBuild, "5137282", SharedFramework, hotpatch: true)]),
            FrameworkAdvisory([valid, valid]),
            FrameworkAdvisory(ids: [.. SharedFramework, "office"]),
            Advisory(FrameworkCve, [valid], SharedFramework, "Windows Hyper-V", ".NET Framework Remote Code Execution Vulnerability")
        })
        {
            var evidence = await Read(Document(advisory), FrameworkCve);
            Assert.Empty(evidence.EvaluateFrameworkOffer("windows_11_24h2", FrameworkTitle));
            Assert.Null(Assert.Single(evidence.Evaluate("windows_11_24h2", "10.0.26100.1")).Affected);
        }
    }

    [Theory]
    [InlineData("Microsoft .NET Framework 4.8.1 on Windows 11")]
    [InlineData("Microsoft .NET Framework 4.8.1 on Windows 11 version 24H2 for x64-based Systems")]
    [InlineData("Microsoft .NET Framework 4.8.1 on Windows 11 version 24H2 AND Windows Server 2025")]
    [InlineData("Microsoft .NET 10.0 on Windows 11 version 24H2")]
    [InlineData("Other application on Microsoft .NET Framework 4.8.1 on Windows 11 version 24H2")]
    public async Task AFrameworkProductMustNameAnUnqualifiedWindowsBranch(string name)
    {
        var body = Document(FrameworkAdvisory(ids: ["12079-21985"]))
            .Replace("Microsoft .NET Framework 3.5 AND 4.8.1 on Windows 11 version 24H2", name);
        var evidence = await Read(body, FrameworkCve);
        Assert.Empty(evidence.EvaluateFrameworkOffer("windows_11_24h2", FrameworkTitle));
    }

    [Theory]
    [InlineData(Subject, "10.0.26200.10000")]
    [InlineData(Subject, "10.0.26300")]
    [InlineData(Subject, "10.0.26300.+1")]
    [InlineData(Subject, "10.0.26300.10248 preview")]
    [InlineData(Subject, "10.0.26300.1.2")]
    [InlineData("windows_11", Fixed)]
    [InlineData("windows_11_25h2", Fixed)]
    [InlineData("windows_server_2025", Fixed)]
    public async Task NeverGuessesMissingOrContradictoryVersionFacts(string subject, string version)
    {
        var evidence = await Read(Document(Advisory()), Cve);
        var result = Assert.Single(evidence.Evaluate(subject, version));
        Assert.Null(result.Affected);
        Assert.NotNull(result.Reason);
        Assert.Null(result.FixedVersion);
    }

    [Fact]
    public async Task RequiresAllApplicableArchitecturesAndAConventionalChannel()
    {
        string[] windows10 = ["12097", "12098", "12099"];
        var body = Document(
            Advisory(ids: ["21946"], fixes: [Fix(ids: ["21946"])]),
            Advisory(Other, [Fix(hotpatch: true)]),
            Advisory("CVE-2026-10003", [Fix("10.0.19045.7943", ids: windows10)], windows10));
        var evidence = await Read(body, Cve, Other, "CVE-2026-10003");
        var desktop = evidence.Evaluate(Subject, "10.0.26300.1");
        Assert.Null(desktop[0].Affected);
        Assert.Null(desktop[1].Affected);
        Assert.True(evidence.Evaluate("windows_10_22h2", "10.0.19045.7942")[2].Affected);
    }

    [Fact]
    public async Task ADisagreementBetweenArchitecturesIsUnknownAtTheBoundary()
    {
        var evidence = await Read(Document(Advisory(fixes:
            [Fix(ids: ["21945"]), Fix("10.0.26300.10240", "5135000", ["21946"])])), Cve);
        Assert.True(Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10239")).Affected);
        Assert.Null(Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10240")).Affected);
        Assert.False(Assert.Single(evidence.Evaluate(Subject, Fixed)).Affected);
    }

    [Fact]
    public async Task WindowsHttpDriverUsesTheOperatingSystemBuildButIisStillRequiresComponentEvidence()
    {
        var body = Document(
            Advisory(component: "Windows HTTP.sys", title: "Windows HTTP.sys Information Disclosure Vulnerability",
                fixes: [Fix("10.0.26300.10185", "5135659", hotpatch: true), Fix()]),
            Advisory(Other, component: "Microsoft Internet Information Services",
                title: "Microsoft Internet Information Services Remote Code Execution Vulnerability"));
        var evidence = await Read(body, Cve, Other);
        var before = evidence.Evaluate(Subject, "10.0.26300.10184");
        Assert.True(before[0].Affected);
        Assert.Equal("KB5135566", before[0].Kb);
        Assert.Null(before[1].Affected);
        Assert.Equal(WindowsKevGap.Component, before[1].Gap);
        Assert.Null(evidence.Evaluate(Subject, "10.0.26300.10184", iisPresent: false)[1].Affected);
        Assert.True(evidence.Evaluate(Subject, "10.0.26300.10184", iisPresent: true)[1].Affected);
        Assert.Null(evidence.Evaluate(Subject, "10.0.26300.10185")[0].Affected);
        Assert.False(evidence.Evaluate(Subject, Fixed)[0].Affected);
    }

    [Fact]
    public async Task IisPresenceLeavesChannelBuildAndExclusionChecksInForce()
    {
        const string component = "Windows Internet Information Services";
        var body = Document(
            Advisory(component: component, title: "Microsoft Internet Information Services Elevation of Privilege Vulnerability",
                fixes: [Fix("10.0.26300.10185", "5135659", hotpatch: true), Fix()]),
            Advisory(Other, [], component: component, status: 4),
            Advisory("CVE-2026-10003", [Fix(hotpatch: true)], component: component),
            Advisory("CVE-2026-10004", [Fix(subType: null)], component: component));
        var evidence = await Read(body, Cve, Other, "CVE-2026-10003", "CVE-2026-10004");
        var before = evidence.Evaluate(Subject, "10.0.26300.10184", iisPresent: true);
        Assert.Equal(new WindowsKevDecision(Cve, true, Fixed, "KB5135566", ComponentEvidence: true), before[0]);
        Assert.False(before[1].Affected);
        Assert.Null(before[2].Affected);
        Assert.Equal(WindowsKevGap.Channel, before[2].Gap);
        Assert.Null(before[3].Affected);
        Assert.Equal(WindowsKevGap.Build, evidence.Evaluate(Subject, "10.0.26200.1", iisPresent: true)[0].Gap);
        Assert.Null(evidence.Evaluate(Subject, "10.0.26200.1", iisPresent: true)[0].Affected);
        Assert.Null(evidence.Evaluate(Subject, "10.0.26300.10185", iisPresent: true)[0].Affected);
        Assert.False(evidence.Evaluate(Subject, Fixed, iisPresent: true)[0].Affected);
        Assert.False(evidence.Evaluate(Subject, Fixed, iisPresent: false)[0].Affected);
    }

    [Theory]
    [InlineData("Windows Hyper-V", "Windows Hyper-V Elevation of Privilege Vulnerability")]
    [InlineData("IIS Express", "IIS Express Remote Code Execution Vulnerability")]
    [InlineData("Windows HTTP.sys", "Microsoft Internet Information Services Remote Code Execution Vulnerability")]
    [InlineData("Internet Information Services", "Windows Kernel Elevation of Privilege Vulnerability")]
    public async Task IisPresenceCannotResolveAnotherOrConflictingComponent(string component, string title)
    {
        var evidence = await Read(Document(Advisory(component: component, title: title)), Cve);
        var decision = Assert.Single(evidence.Evaluate(Subject, "10.0.26300.1", iisPresent: true));
        Assert.Null(decision.Affected);
        Assert.Equal("KB5135566", decision.Kb);
    }

    [Theory]
    [InlineData("Microsoft Internet Information Services", "Microsoft Internet Information Services Remote Code Execution Vulnerability")]
    [InlineData("Windows HTTPXsys", "Windows HTTP.sys Information Disclosure Vulnerability")]
    [InlineData("Windows HTTP.sys", "Microsoft Internet Information Services Remote Code Execution Vulnerability")]
    [InlineData("IIS", "Windows Kernel Elevation of Privilege Vulnerability")]
    [InlineData("Windows Hyper-V", "Windows Hyper-V Elevation of Privilege Vulnerability")]
    [InlineData("Unknown feature", "Windows Elevation of Privilege Vulnerability")]
    public async Task DoesNotAssertOptionalComponentsFromAnAffectedWindowsProduct(string component, string title)
    {
        var body = Document(Advisory(component: component, title: title));
        var evidence = await Read(body, Cve);
        var vulnerableBuild = Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10240"));
        Assert.Null(vulnerableBuild.Affected);
        Assert.NotNull(vulnerableBuild.Reason);
        Assert.Equal("KB5135566", vulnerableBuild.Kb);
        Assert.False(Assert.Single(evidence.Evaluate(Subject, Fixed)).Affected);
    }

    // The December 2026 KEV comparison: Falcon reported these on unpatched builds while every one
    // stayed a component gap here, because the title names the binary or service, not "Windows".
    [Theory]
    [InlineData("Windows Remote Desktop", "Windows Remote Desktop Services Elevation of Privilege Vulnerability")]
    [InlineData("MSHTML Framework", "MSHTML Framework Security Feature Bypass Vulnerability")]
    [InlineData("Windows Remote Access Connection Manager", "Windows Remote Access Connection Manager Denial of Service Vulnerability")]
    [InlineData("Desktop Window Manager", "Desktop Window Manager Information Disclosure Vulnerability")]
    [InlineData("Windows IKE Extension", "Windows Internet Key Exchange (IKE) Service Extensions Remote Code Execution Vulnerability")]
    [InlineData("Host Process for Windows Tasks", "Host Process for Windows Tasks Elevation of Privilege Vulnerability")]
    [InlineData("Windows Kernel", "Win32k Elevation of Privilege Vulnerability")]
    [InlineData("windows ntlm", "NTLM Hash Disclosure Spoofing Vulnerability")]
    public async Task AnInboxComponentTagUsesTheOperatingSystemBuild(string component, string title)
    {
        var evidence = await Read(Document(Advisory(component: component, title: title)), Cve);
        Assert.Equal(new WindowsKevDecision(Cve, true, Fixed, "KB5135566"),
            Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10240")));
        Assert.False(Assert.Single(evidence.Evaluate(Subject, Fixed)).Affected);
        Assert.Null(Assert.Single(evidence.Evaluate(Subject, "10.0.26200.1")).Affected);
    }

    [Theory]
    [InlineData("Microsoft Windows", "Windows DNS Server Remote Code Execution Vulnerability")]
    [InlineData("Windows Hyper-V NT Kernel Integration VSP", "Windows Hyper-V NT Kernel Integration VSP Elevation of Privilege Vulnerability")]
    [InlineData("Windows Active Directory", "Active Directory Domain Services Elevation of Privilege Vulnerability")]
    [InlineData("Windows Server Update Service", "Windows Server Update Service (WSUS) Remote Code Execution Vulnerability")]
    [InlineData("Windows Kernel", "Windows Hyper-V Elevation of Privilege Vulnerability")]
    [InlineData("Windows Remote Desktop", "Windows Remote Desktop Gateway (RD Gateway) Remote Code Execution Vulnerability")]
    [InlineData("Windows Shell", "Microsoft Office Remote Code Execution Vulnerability")]
    [InlineData("Windows Remote Desktop Services Extra", "Windows Remote Desktop Services Elevation of Privilege Vulnerability")]
    public async Task AnOptionalRoleStillNeedsComponentEvidenceWhateverItsTag(string component, string title)
    {
        var evidence = await Read(Document(Advisory(component: component, title: title)), Cve);
        var decision = Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10240"));
        Assert.Null(decision.Affected);
        Assert.Equal(WindowsKevGap.Component, decision.Gap);
        Assert.False(Assert.Single(evidence.Evaluate(Subject, Fixed)).Affected);
    }

    [Fact]
    public async Task EveryTagMustNameAnInboxComponentAndAMissingTagProvesNothing()
    {
        object Row(string cve, object[] notes) => new
        {
            CVE = cve,
            Title = new { Value = "Windows Remote Desktop Services Elevation of Privilege Vulnerability" },
            Notes = notes,
            ProductStatuses = new[] { new { Type = 3, ProductID = Desktop } },
            Remediations = new[] { Fix() }
        };
        var body = Document(
            Row(Cve, [new { Type = 7, Title = "Windows Remote Desktop", Value = "Windows Remote Desktop" },
                new { Type = 7, Title = "Role: Windows Hyper-V", Value = "Role: Windows Hyper-V" }]),
            Row(Other, [new { Type = 1, Title = "Description", Value = "Windows Remote Desktop" }]),
            Row("CVE-2026-10003", [new { Type = 7, Title = "Windows Remote Desktop", Value = "Windows Hyper-V" }]));
        var evidence = await Read(body, Cve, Other, "CVE-2026-10003");
        Assert.All(evidence.Evaluate(Subject, "10.0.26300.10240"), d =>
        {
            Assert.Null(d.Affected);
            Assert.Equal(WindowsKevGap.Component, d.Gap);
        });
    }

    [Fact]
    public async Task AnIisAdvisoryShowsAVulnerableBuildWithTheComponentAbsentWithoutEverClearingIt()
    {
        const string iis = "Microsoft Internet Information Services";
        var evidence = await Read(Document(Advisory(component: iis, title: iis + " Remote Code Execution Vulnerability")), Cve);
        var absent = Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10184", iisPresent: false));
        Assert.Null(absent.Affected);
        Assert.Equal(WindowsKevGap.ComponentAbsent, absent.Gap);
        Assert.Equal(Fixed, absent.FixedVersion);
        Assert.Equal(WindowsKevGap.Component, Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10184")).Gap);
        Assert.True(Assert.Single(evidence.Evaluate(Subject, "10.0.26300.10184", iisPresent: true)).Affected);
        // At the fixed build the answer is the build's, whatever the component.
        Assert.False(Assert.Single(evidence.Evaluate(Subject, Fixed, iisPresent: false)).Affected);
        // A non-IIS optional component never takes the IIS reading.
        var hyperV = await Read(Document(Advisory(component: "Windows Hyper-V")), Cve);
        Assert.Equal(WindowsKevGap.Component, Assert.Single(hyperV.Evaluate(Subject, "10.0.26300.10184", iisPresent: false)).Gap);
    }

    private static object ChromiumAdvisory(string cve, object[] fixes, string[]? ids = null) => new
    {
        CVE = cve,
        Title = new { Value = "Chromium: " + cve + " Use after free in XML" },
        Notes = new[] { new { Type = 7, Title = "Microsoft Edge (Chromium-based)", Value = "Microsoft Edge (Chromium-based)" } },
        ProductStatuses = new[] { new { Type = 3, ProductID = ids ?? ["edge", "edge-es"] } },
        Remediations = fixes
    };

    [Fact]
    public async Task ChromiumCvesKeepMicrosoftsFixedEdgeVersionPerChannel()
    {
        var body = Document(
            ChromiumAdvisory(Cve, [Fix("157.0.4341.46", "Release Notes", ["edge"]), Fix("156.0.4314.80", "Release Notes", ["edge-es"])]),
            // Microsoft's 2021 Edge entries list the product with no remediation at all.
            ChromiumAdvisory(Other, []),
            ChromiumAdvisory("CVE-2026-10003", [Fix("157.0", "Release Notes", ["edge"])], ["edge"]),
            ChromiumAdvisory("CVE-2026-10004", [Fix("150.0.1.2", "Release Notes", ["edge"])], ["edge"]));
        var evidence = await Read(body, Cve, Other, "CVE-2026-10003", "CVE-2026-10004");
        Assert.Equal([Cve, Other, "CVE-2026-10003", "CVE-2026-10004"], evidence.EdgeCves.Order());
        var old = evidence.EvaluateEdge("156.0.4314.42");
        Assert.True(old[Cve]);
        Assert.False(old.ContainsKey(Other));
        Assert.False(old.ContainsKey("CVE-2026-10003"));
        Assert.False(old["CVE-2026-10004"]);
        Assert.Null(evidence.EvaluateEdge("156.0.4320.1")[Cve]);
        Assert.False(evidence.EvaluateEdge("157.0.4341.46")[Cve]);
        Assert.Empty(evidence.EvaluateEdge("157"));
        Assert.Equal("157.0.4341.46", evidence.EdgeFixedVersion(Cve));
        // No Windows product is listed, so the operating system is never judged by these.
        Assert.All(evidence.Evaluate(Subject, "10.0.26300.1"), d => Assert.NotEqual(true, d.Affected));
    }

    [Fact]
    public async Task MissingMalformedAndUnrelatedFixesCannotCreateRanges()
    {
        var body = Document(Advisory(fixes: [Fix(type: 3), Fix(ids: Server)]),
            Advisory(Other, [Fix("10.0.26300")]), Advisory("CVE-2026-10003", [Fix(), Fix(null, hotpatch: true)]),
            Advisory("CVE-2026-10004", [Fix(kb: "KB5135566 unrelated text")]));
        var evidence = await Read(body, Cve, Other, "CVE-2026-10003", "CVE-2026-10004");
        Assert.False(evidence.Complete);
        Assert.Equal(3, evidence.UnresolvedCount);
        var decisions = evidence.Evaluate(Subject, "10.0.26300.10000");
        Assert.All(decisions.Take(3), d => Assert.Null(d.Affected));
        Assert.True(decisions[3].Affected);
        Assert.Null(decisions[3].Kb);
    }

    [Fact]
    public async Task ExplicitExclusionsAndOtherProductsAreDistinctFromMalformedEvidence()
    {
        var body = Document(Advisory(fixes: Array.Empty<object>(), status: 4),
            Advisory(Other, Array.Empty<object>(), ["office"], "Microsoft Office"),
            Advisory("CVE-2026-10003", status: 4),
            new { CVE = "CVE-2026-10004", ProductStatuses = "invalid" },
            Advisory("CVE-2026-10005"));
        var evidence = await Read(body, Cve, Other, "CVE-2026-10003", "CVE-2026-10004", "CVE-2026-10005");
        Assert.Equal(2, evidence.UnresolvedCount);
        var decisions = evidence.Evaluate(Subject, "10.0.26300.10000");
        Assert.False(decisions[0].Affected);
        Assert.False(decisions[1].Affected);
        Assert.Null(decisions[2].Affected);
        Assert.Null(decisions[3].Affected);
        Assert.True(decisions[4].Affected);
    }

    [Fact]
    public async Task AComponentNoteCanNarrowAGenericWindowsTitle()
    {
        var body = Document(new
        {
            CVE = Cve,
            Title = new { Value = "Windows Remote Code Execution Vulnerability" },
            Notes = new[] { new { Type = 7, Title = "Windows", Value = "Internet Information Services" } },
            ProductStatuses = new[] { new { Type = 3, ProductID = Desktop } },
            Remediations = new[] { Fix() }
        });
        var evidence = await Read(body, Cve);
        Assert.Null(Assert.Single(evidence.Evaluate(Subject, "10.0.26300.1")).Affected);
    }

    [Fact]
    public async Task AUsableReleaseSurvivesAnIncompleteOneWithinTheSameCve()
    {
        var body = Document(Advisory(ids: [.. Desktop, .. Server],
            fixes: [Fix(), Fix("10.0.26100", ids: Server)]));
        var evidence = await Read(body, Cve);
        Assert.False(evidence.Complete);
        Assert.True(Assert.Single(evidence.Evaluate(Subject, "10.0.26300.1")).Affected);
        Assert.Null(Assert.Single(evidence.Evaluate("windows_server_2025", "10.0.26100.1")).Affected);
    }

    [Fact]
    public async Task AnInvalidProductDoesNotEraseUnrelatedEvidenceInTheSameDocument()
    {
        var body = Document(Advisory(), Advisory(Other, Array.Empty<object>(), ["office"]))
            .Replace("\"Value\":\"Microsoft Office 2019\"", "\"Value\":42");
        var evidence = await Read(body, Cve, Other);
        Assert.Equal(1, evidence.UnresolvedCount);
        var decisions = evidence.Evaluate(Subject, "10.0.26300.10000");
        Assert.True(decisions[0].Affected);
        Assert.Null(decisions[1].Affected);
    }

    [Fact]
    public async Task ReadsOnePublicDocumentAcrossClientsAndCachesFactsBeyondTheFirstSelection()
    {
        var stub = new Stub(_ => Json(Document(Advisory(), Advisory(Other), Advisory("CVE-2026-10003"))));
        using var http = new HttpClient(stub);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = new WindowsKevClient(http, cache, new Clock());
        var requested = new Dictionary<string, DateTimeOffset> { [Cve.ToLowerInvariant()] = Now };
        var first = await client.ReadAsync(requested, CancellationToken.None);
        requested[Other] = Now;
        using var secondClient = new WindowsKevClient(http, cache, new Clock());
        var second = await secondClient.ReadAsync(requested, CancellationToken.None);

        Assert.Equal("2026-Dec", Assert.Single(stub.Documents));
        Assert.Equal(Cve, Assert.Single(first.Evaluate(Subject, Fixed)).Cve);
        Assert.Equal(new[] { Cve, Other }, second.Evaluate(Subject, Fixed).Select(d => d.Cve));
    }

    [Fact]
    public async Task AFailedMonthPreservesOtherDecisionsAndCanBeRetried()
    {
        var attempts = 0;
        var stub = new Stub(month => month == "2026-Dec" ? Json(Document(Advisory())) :
            ++attempts == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(Document(Advisory(Other))));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var dates = new Dictionary<string, DateTimeOffset> { [Cve] = Now, [Other] = Now.AddMonths(-1) };

        var partial = await client.ReadAsync(dates, CancellationToken.None);
        Assert.False(partial.Complete);
        Assert.Equal(1, partial.UnresolvedCount);
        var decisions = partial.Evaluate(Subject, "10.0.26300.10000");
        Assert.True(decisions[0].Affected);
        Assert.Null(decisions[1].Affected);
        Assert.NotNull(decisions[1].Reason);

        var complete = await client.ReadAsync(dates, CancellationToken.None);
        Assert.True(complete.Complete);
        Assert.Equal(new[] { "2026-Dec", "2026-Nov", "2026-Nov" }, stub.Documents);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("empty")]
    [InlineData("oversize")]
    [InlineData("network")]
    [InlineData("timeout")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("wrong-month")]
    [InlineData("partial-content")]
    [InlineData("duplicate-property")]
    public async Task AnUnavailableOrAmbiguousAdvisoryNeverGivesAnAllClear(string failure)
    {
        var stub = new Stub(_ =>
        {
            if (failure == "network") throw new HttpRequestException();
            if (failure == "timeout") throw new TaskCanceledException();
            if (failure == "malformed") return Json("{");
            if (failure == "partial-content")
            {
                var response = Json(Document(Advisory()));
                response.StatusCode = HttpStatusCode.PartialContent;
                return response;
            }
            if (failure == "duplicate-property")
                return Json("{\"ProductTree\":null," + Document(Advisory())[1..]);
            if (failure == "empty") return Json("{}");
            if (failure == "missing") return Json(Document(Advisory(Other)));
            if (failure == "duplicate") return Json(Document(Advisory(), Advisory()));
            if (failure == "wrong-month")
                return Json(Document(Advisory()).Replace("{\"ProductTree\"",
                    "{\"DocumentTracking\":{\"Identification\":{\"ID\":{\"Value\":\"2026-Feb\"}}},\"ProductTree\""));
            var large = Json(Document(Advisory()));
            large.Content.Headers.ContentLength = long.MaxValue;
            return large;
        });
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var evidence = await client.ReadAsync(new Dictionary<string, DateTimeOffset> { [Cve] = Now }, CancellationToken.None);
        Assert.False(evidence.Complete);
        Assert.Equal(1, evidence.UnresolvedCount);
        Assert.Null(Assert.Single(evidence.Evaluate(Subject, Fixed)).Affected);
        Assert.Equal(stub.Documents.Count, stub.Documents.Distinct().Count());
    }

    [Fact]
    public async Task AnAdjacentReleaseCanResolvePublicationLagAcrossAYearBoundary()
    {
        var stub = new Stub(month => Json(Document(Advisory(month == "2025-Dec" ? Cve : Other))));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var january = new DateTimeOffset(2026, 2, 1, 1, 0, 0, TimeSpan.FromHours(2));
        var result = await client.ReadAsync(new Dictionary<string, DateTimeOffset> { [Cve] = january }, CancellationToken.None);
        Assert.True(result.Complete);
        Assert.Equal(new[] { "2026-Jan", "2025-Dec" }, stub.Documents);
    }

    [Fact]
    public async Task HistoricalWorkIsBoundedAndWarmReadsProgressToOlderMonths()
    {
        var entries = Enumerable.Range(0, 18).ToDictionary(i => $"CVE-2025-{20000 + i}", i => Now.AddMonths(-i));
        entries["CVE-2021-20018"] = Now.AddYears(-5);
        var byMonth = entries.ToDictionary(p => p.Value.ToString("yyyy-MMM", CultureInfo.InvariantCulture), p => p.Key);
        var stub = new Stub(month => Json(Document(Advisory(byMonth[month]))));
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var cold = await client.ReadAsync(entries, CancellationToken.None);
        Assert.Equal(16, stub.Documents.Count);
        Assert.Equal(3, cold.UnresolvedCount);
        Assert.False(cold.Complete);
        Assert.True(cold.MoreDocumentsPending);
        var warm = await client.ReadAsync(entries, CancellationToken.None);
        Assert.True(warm.Complete);
        Assert.False(warm.MoreDocumentsPending);
        Assert.Equal(19, stub.Documents.Count);
        Assert.Contains("2021-Dec", stub.Documents);
    }

    [Fact]
    public async Task InvalidDatesAndIdentifiersNeverReachTheNetwork()
    {
        var stub = new Stub(_ => throw new InvalidOperationException());
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        var result = await client.ReadAsync(new Dictionary<string, DateTimeOffset>
        {
            [Cve] = Now.AddDays(1), [Other] = DateTimeOffset.MinValue, ["invalid"] = Now
        }, CancellationToken.None);
        Assert.Equal(3, result.UnresolvedCount);
        Assert.All(result.Evaluate(Subject, Fixed), d => Assert.Null(d.Affected));
        Assert.Empty(stub.Documents);
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var cancellation = new CancellationTokenSource();
        var stub = new Stub(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        using var http = new HttpClient(stub);
        using var client = new WindowsKevClient(http, timeProvider: new Clock());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ReadAsync(new Dictionary<string, DateTimeOffset> { [Cve] = Now }, cancellation.Token));
    }
}
