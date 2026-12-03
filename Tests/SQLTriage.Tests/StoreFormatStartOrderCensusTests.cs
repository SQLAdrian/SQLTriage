/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Rows S1, SV1 and SV4 of INV-H1 (lane bundle-history-stores-honest, D2' and SV0; Adrian's rulings A1 "At first start, before
/// writers" and A2 "Start workers after the rewrite"): the desktop runs <c>SqliteCipherHelper.ConvertStoresAtStart</c> before
/// the container that constructs the store services exists (S1); the service host runs it as the first step of its first
/// hosted service, <c>StoreFormatStartService</c>, registered before <c>builder.Build</c>, and starts no store writer outside
/// that service (SV1, SV4). Nothing else calls the step. STRUCTURE (CLAUDE.md generation rule 2(b)): decoded call instructions
/// resolved to methods through <see cref="U3IlGraph"/>, and their IL offsets. The behaviour rows are in
/// <c>StoreIncrementalFormatTests</c> and <c>StoreFormatStartServiceTests</c> (SV1, SV2 on a built host).
/// </summary>
[PinsNoProductNumber("pins no number: asserts an ORDER in named methods (the start step's call before the container or "
    + "before the start block) and named caller sets (named sites and an order, never a total). Nothing frozen, nothing to invalidate.")]
public sealed class StoreFormatStartOrderCensusTests
{
    private readonly ITestOutputHelper _out;
    public StoreFormatStartOrderCensusTests(ITestOutputHelper output) => _out = output;

    private static bool IsStep(MethodBase m) => m.DeclaringType == typeof(SqliteCipherHelper) && m.Name == "ConvertStoresAtStart";

    private static string At(IEnumerable<U3IlGraph.Call> calls) => string.Join(",", calls.Select(c => $"IL_{c.Offset:X4}"));

    /// <summary>
    /// S1, STRUCTURE: in <c>App.OnStartupAsync</c> the lambda that calls the start step is handed to Task.Run and AWAITED
    /// before <c>AddSharedServices</c> and <c>BuildServiceProvider</c>, so no store service can be constructed before it ends.
    /// And only the desktop start and <c>StoreFormatStartService.StartAsync</c> call the step (S6: a store's own transaction
    /// never runs the rewrite). Mutant MH4' (the desktop call moved after the container) turns this red.
    /// </summary>
    [Fact]
    public void S1_the_desktop_runs_the_start_step_before_the_container_that_builds_the_stores()
    {
        var g = U3IlGraph.Product();

        // Desktop start block: OnStartupAsync's own body (its state machine), lambdas located by their ldftn.
        var app = typeof(SQLTriage.App);
        var onStart = I1ConfigStoreAnalyzer.DeclaredMethods(app).Single(m => m.Name == "OnStartupAsync");
        var body = g.BodyCalls(onStart).ToList();
        var stepLambdas = body.Where(c => c.Callee.DeclaringType != null && U3IlGraph.Root(c.Callee.DeclaringType) == app
                                          && c.Callee.Name.StartsWith("<", StringComparison.Ordinal)
                                          && g.CallsOf(c.Callee).Any(x => IsStep(x.Callee))).ToList();
        var shared = body.Where(c => c.Callee.Name == "AddSharedServices").ToList();
        var provider = body.Where(c => c.Callee.Name == "BuildServiceProvider").ToList();
        Assert.NotEmpty(shared);
        Assert.NotEmpty(provider);
        Assert.True(stepLambdas.Count == 1, $"OnStartupAsync creates {stepLambdas.Count} lambdas that call ConvertStoresAtStart, expected one");
        var at = stepLambdas[0];
        _out.WriteLine($"OnStartupAsync: step lambda {at.Callee.Name} at IL_{at.Offset:X4} in {at.Caller.Name}; AddSharedServices at "
                       + $"{At(shared)}; BuildServiceProvider at {At(provider)}");
        Assert.All(shared.Concat(provider), c => Assert.True(c.Caller == at.Caller && at.Offset < c.Offset,
            $"S1: the start step's lambda (IL_{at.Offset:X4}) must come before {c.Callee.Name} (IL_{c.Offset:X4}) in the same body"));
        var i = body.IndexOf(at);
        var run = body.FindIndex(i, c => c.Callee.DeclaringType == typeof(Task) && c.Callee.Name == "Run");
        var awaiter = run < 0 ? -1 : body.FindIndex(run, c => c.Callee.Name == "GetAwaiter");
        var firstContainer = body.FindIndex(c => c.Callee.Name == "AddSharedServices");
        Assert.True(run > i && awaiter > run && awaiter < firstContainer,
            "S1: the start step must be handed to Task.Run and awaited before the container is registered");

        // F3 (fix round 1): inside the lambda the step is handed the install folder, AppDomain.CurrentDomain.BaseDirectory
        // (mutant GT2d, Path.GetTempPath() in its place, turns this red). F4 (rows S8/S9): the lambda reads the host
        // lease (HostRole.HostOfThisInstallIsLiveAtStart) BEFORE the step, so a live service keeps the rewrite (mutant
        // MH12c, the answer replaced by false, turns this red).
        var inLambda = g.CallsOf(at.Callee).OrderBy(c => c.Offset).ToList();
        _out.WriteLine("step lambda calls: " + string.Join(", ", inLambda.Select(c => $"{c.Callee.DeclaringType?.Name}.{c.Callee.Name}@IL_{c.Offset:X4}")));
        var stepIn = inLambda.FindIndex(c => IsStep(c.Callee));
        var baseDir = inLambda.FindIndex(c => c.Callee.DeclaringType == typeof(AppDomain) && c.Callee.Name == "get_BaseDirectory");
        var leaseRead = inLambda.FindIndex(c => c.Callee.DeclaringType == typeof(HostRole) && c.Callee.Name == "HostOfThisInstallIsLiveAtStart");
        Assert.True(stepIn >= 0 && baseDir >= 0 && baseDir < stepIn && !inLambda.Any(c => c.Callee.DeclaringType == typeof(System.IO.Path)),
            "S1/F3: the desktop must hand the start step AppDomain.CurrentDomain.BaseDirectory, the install folder its stores live under");
        Assert.True(leaseRead >= 0 && leaseRead < stepIn,
            "S1/S8: the desktop start step must read the host lease (HostRole.HostOfThisInstallIsLiveAtStart) before it rewrites anything");

        // Only the two start paths call the step.
        var callers = g.CallersOf(IsStep).Select(x => U3IlGraph.Name(x.Owner)).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
        _out.WriteLine("callers of ConvertStoresAtStart: " + string.Join(", ", callers));
        Assert.Equal(new[] { "SQLTriage.App.OnStartupAsync", "SQLTriage.Data.Services.StoreFormatStartService.StartAsync" }, callers);
    }

    /// <summary>
    /// GR1 (fix round 2), STRUCTURE: the desktop's lease read reads THIS install's lease folder. <c>HostRole.HostOfThisInstallIsLiveAtStart</c>
    /// calls <c>HostRole.RealInputs</c> and hands its result to <c>HostRole.HostOfThisInstallIsLive</c>; and <c>RealInputs</c> loads
    /// <c>HostRole.get_ConfigDir</c>, the same producer <c>HostRole.Status</c> reads (through <c>RealInputs</c>). Mutant GX1 (the
    /// answer replaced by false) and GX1b (the inputs built on AppContext.BaseDirectory in place of RealInputs) turn this red.
    /// </summary>
    [Fact]
    public void GR1_the_desktop_lease_read_reads_this_installs_lease_folder()
    {
        var g = U3IlGraph.Product();
        const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
        var atStart = typeof(HostRole).GetMethod("HostOfThisInstallIsLiveAtStart", Any, Type.EmptyTypes);
        var realInputs = typeof(HostRole).GetMethod("RealInputs", Any);
        var status = typeof(HostRole).GetMethod("Status", Any, Type.EmptyTypes);
        Assert.True(atStart != null && realInputs != null && status != null,
            "GR1: HostRole.HostOfThisInstallIsLiveAtStart, RealInputs or Status is absent: re-anchor this guard");

        var calls = g.CallsOf(atStart!).OrderBy(c => c.Offset).ToList();
        _out.WriteLine("HostOfThisInstallIsLiveAtStart calls: " + string.Join(", ", calls.Select(c => $"{c.Callee.DeclaringType?.Name}.{c.Callee.Name}@IL_{c.Offset:X4}")));
        var inputsAt = calls.FindIndex(c => c.Callee.DeclaringType == typeof(HostRole) && c.Callee.Name == "RealInputs");
        var liveAt = calls.FindIndex(c => c.Callee.DeclaringType == typeof(HostRole) && c.Callee.Name == "HostOfThisInstallIsLive");
        Assert.True(inputsAt >= 0 && liveAt > inputsAt,
            "GR1: HostOfThisInstallIsLiveAtStart must call HostRole.RealInputs and hand it to HostOfThisInstallIsLive");

        var inInputs = g.CallsOf(realInputs!).ToList();
        _out.WriteLine("RealInputs calls: " + string.Join(", ", inInputs.Select(c => $"{c.Callee.DeclaringType?.Name}.{c.Callee.Name}@IL_{c.Offset:X4}")));
        Assert.True(inInputs.Count(c => c.Callee.DeclaringType == typeof(HostRole) && c.Callee.Name == "get_ConfigDir") == 1,
            "GR1: HostRole.RealInputs must load HostRole.ConfigDir, this install's lease folder");
        Assert.True(g.CallsOf(status!).Any(c => c.Callee == realInputs),
            "GR1: HostRole.Status no longer reads RealInputs: the desktop lease read and the defer decision may read different folders");
    }

    /// <summary>The service host's writer starts: the licence start, the host diagnostics, the lease and its heartbeat, and
    /// the engines. Each must be called, inside WindowsServiceHost, only from the start block (SV4).</summary>
    private static bool IsWriterStart(MethodBase m) =>
        (m.DeclaringType == typeof(WindowsServiceHost) && m.Name is "InitializeBackgroundServices" or "InitializeHostDiagnostics")
        || (m.DeclaringType == typeof(HostEngineLeaseWriter) && m.Name is nameof(HostEngineLeaseWriter.TryAcquire) or nameof(HostEngineLeaseWriter.StartHeartbeat))
        || (m.DeclaringType == typeof(SQLTriage.Data.Services.Licensing.LicenseService)
            && m.Name is nameof(SQLTriage.Data.Services.Licensing.LicenseService.Initialize) or nameof(SQLTriage.Data.Services.Licensing.LicenseService.StartLeaseRecheck));

    private const string StartBlock = "g__StartWorkersAfterStoreFormat";

    /// <summary>The start service, reached BY NAME so this class compiles against the base build (dev 12a23d24), where SV4 is
    /// RED on behaviour: the base RunServer starts every writer itself, before app.Run().</summary>
    private static readonly Type? StartService =
        typeof(WindowsServiceHost).Assembly.GetType("SQLTriage.Data.Services.StoreFormatStartService");

    /// <summary>
    /// SV4, STRUCTURE: every call, anywhere in WindowsServiceHost, to a store writer start (licence Initialize and
    /// StartLeaseRecheck, InitializeHostDiagnostics, the lease's TryAcquire and StartHeartbeat, InitializeBackgroundServices)
    /// is inside RunServer's start block, the local function StartWorkersAfterStoreFormat that StoreFormatStartService runs
    /// after the store rewrite. So RunServer's own body starts no writer before app.Run(). Mutant MH10'
    /// (InitializeBackgroundServices back before app.Run) turns this red.
    /// </summary>
    [Fact]
    public void SV4_the_service_host_starts_no_store_writer_outside_its_start_block()
    {
        var g = U3IlGraph.Product();
        var starts = g.CallersOf(IsWriterStart)
            .Where(x => x.Call.Caller.DeclaringType != null && U3IlGraph.Root(x.Call.Caller.DeclaringType) == typeof(WindowsServiceHost))
            .Select(x => x.Call).ToList();
        foreach (var c in starts) _out.WriteLine($"writer start {c.Callee.DeclaringType?.Name}.{c.Callee.Name} in {c.Caller.Name} at IL_{c.Offset:X4}");
        var outside = starts.Where(c => !c.Caller.Name.Contains(StartBlock, StringComparison.Ordinal)).ToList();
        Assert.True(outside.Count == 0, "SV4: a store writer is started outside the start block (before app.Run()): "
            + string.Join("; ", outside.Select(c => $"{c.Callee.Name} in {c.Caller.Name} at IL_{c.Offset:X4}")));
        foreach (var name in new[] { "InitializeBackgroundServices", nameof(HostEngineLeaseWriter.TryAcquire), nameof(HostEngineLeaseWriter.StartHeartbeat),
                                     nameof(SQLTriage.Data.Services.Licensing.LicenseService.Initialize),
                                     nameof(SQLTriage.Data.Services.Licensing.LicenseService.StartLeaseRecheck), "InitializeHostDiagnostics" })
            Assert.True(starts.Any(c => c.Callee.Name == name), $"SV4: the start block no longer calls {name}: re-anchor this guard");
    }

    /// <summary>
    /// SV1, STRUCTURE: <c>WindowsServiceHost.RunServer</c> never calls the start step itself; it calls
    /// <c>StoreFormatStartService.Register</c> exactly once, BEFORE <c>WebApplicationBuilder.Build</c> (so the service is in
    /// the collection before Build appends the web host's own hosted service), handing it the start block (its ldftn before
    /// the Register call). And <c>StoreFormatStartService.StartAsync</c> calls the step BEFORE it invokes the block. The
    /// built host's order is <c>StoreFormatStartServiceTests</c>. Mutants MH11 (Register after Build) and MH4' on the
    /// service shape (the block invoked before the step) turn this red.
    /// </summary>
    [Fact]
    public void SV1_the_service_host_hands_its_start_block_to_the_start_service_before_Build()
    {
        var g = U3IlGraph.Product();
        Assert.True(StartService != null, "SV1: StoreFormatStartService is absent: the service host has no first hosted service that rewrites the stores");
        var runServer = typeof(WindowsServiceHost).GetMethod("RunServer", BindingFlags.NonPublic | BindingFlags.Static)!;
        var calls = g.CallsOf(runServer).ToList();
        var step = calls.Where(c => IsStep(c.Callee)).ToList();
        var register = calls.Where(c => c.Callee.DeclaringType == StartService && c.Callee.Name == "Register").ToList();
        var build = calls.Where(c => c.Callee.Name == "Build" && c.Callee.DeclaringType?.Name == "WebApplicationBuilder").ToList();
        var block = calls.Where(c => c.Callee.Name.Contains(StartBlock, StringComparison.Ordinal)).ToList();
        _out.WriteLine($"RunServer: step at [{At(step)}]; start block ldftn at [{At(block)}]; Register at [{At(register)}]; Build at [{At(build)}]");
        Assert.True(step.Count == 0, $"SV1: RunServer calls ConvertStoresAtStart itself at {At(step)}; the service host runs it only in StoreFormatStartService");
        Assert.True(build.Count == 1, $"RunServer calls WebApplicationBuilder.Build at {build.Count} sites: re-anchor this guard");
        Assert.True(register.Count == 1 && register[0].Offset < build[0].Offset,
            "SV1: RunServer must call StoreFormatStartService.Register exactly once, before builder.Build");
        Assert.True(block.Count == 1 && block[0].Offset < register[0].Offset,
            "SV1: RunServer must hand its start block (StartWorkersAfterStoreFormat) to StoreFormatStartService.Register");

        // F3 (fix round 1): the data directory Register hands the start step is the install folder, AppContext.BaseDirectory:
        // the calls that load Register's arguments (after builder.Services) hold exactly one AppContext.get_BaseDirectory
        // and nothing from System.IO.Path. Mutant GT2 (Path.GetTempPath() in its place) turns this red.
        var ordered = calls.OrderBy(c => c.Offset).ToList();
        var regAt = ordered.FindIndex(c => c.Offset == register[0].Offset && c.Callee == register[0].Callee);
        var servicesAt = regAt < 0 ? -1 : ordered.FindLastIndex(regAt, c => c.Callee.Name == "get_Services");
        var args = servicesAt < 0 ? new List<U3IlGraph.Call>() : ordered.Skip(servicesAt + 1).Take(regAt - servicesAt - 1).ToList();
        _out.WriteLine("Register's argument calls: " + string.Join(", ", args.Select(c => $"{c.Callee.DeclaringType?.Name}.{c.Callee.Name}@IL_{c.Offset:X4}")));
        Assert.True(servicesAt >= 0
                    && args.Count(c => c.Callee.DeclaringType == typeof(AppContext) && c.Callee.Name == "get_BaseDirectory") == 1
                    && !args.Any(c => c.Callee.DeclaringType == typeof(System.IO.Path)),
            "SV1/F3: RunServer must hand StoreFormatStartService.Register AppContext.BaseDirectory, the install folder its stores live under");

        var startAsync = StartService!.GetMethod("StartAsync")!;
        var inner = g.BodyCalls(startAsync).ToList();
        var stepAt = inner.FindIndex(c => IsStep(c.Callee));
        var invokeAt = inner.FindIndex(c => c.Callee.Name == "Invoke" && c.Callee.DeclaringType?.Name == "Action`1");
        _out.WriteLine($"StoreFormatStartService.StartAsync: step #{stepAt}, start block invoke #{invokeAt}");
        Assert.True(stepAt >= 0 && invokeAt > stepAt, "SV1: StoreFormatStartService.StartAsync must run the start step BEFORE the start block");
    }
}
