/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Rows SV1 and SV2 of INV-H1 (lane bundle-history-stores-honest, SV0; Adrian's ruling A2, 2026-11-15: "Start workers after
/// the rewrite"), on a BUILT host: a real WebApplication with a real Kestrel listener on loopback, composed with the shipped
/// registration (<c>StoreFormatStartService.Register</c>, the one call RunServer makes before Build:
/// <c>StoreFormatStartOrderCensusTests</c>). A hosted service added BEFORE the start service and one added after it both
/// start after it; its start block runs only once the store file reads back INCREMENTAL, and Kestrel is not yet listening
/// while it runs. Never the service itself: no SCM, no install, no :5155 (the SCM timeout stays BELIEVED).
///
/// <para>The store file is built by this build's own opener on a scratch folder (ruling R2), set to NONE by VACUUM. The
/// start service is reached BY NAME, so this class compiles against the base build (dev 12a23d24); there the start block is
/// an ordinary hosted service with no rewrite before it (the base host starts its writers with none), and SV1 is RED on
/// behaviour.</para>
/// </summary>
public sealed class StoreFormatStartServiceTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _root;

    public StoreFormatStartServiceTests(ITestOutputHelper output)
    {
        _out = output;
        _root = Path.Combine(Path.GetTempPath(), "sfss-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { /* test cleanup */ }
    }

    private static readonly Type? StartService =
        typeof(WindowsServiceHost).Assembly.GetType("SQLTriage.Data.Services.StoreFormatStartService");

    private static readonly MethodInfo? RegisterMethod =
        StartService?.GetMethod("Register", BindingFlags.NonPublic | BindingFlags.Static);

    private static string Cs(string path) => $"Data Source={path};Mode=ReadWriteCreate;Pooling=False";

    private static long Mode(string path)
    {
        using var c = SqliteCipherHelper.OpenEncrypted(Cs(path));
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA auto_vacuum;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>governance-history.db (a root-folder store) with real rows, made by this build's opener, then set to NONE.</summary>
    private static string MakeNoneStore(string dir)
    {
        var path = Path.Combine(dir, "governance-history.db");
        using (var c = SqliteCipherHelper.OpenEncrypted(Cs(path)))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandTimeout = 0;
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS rows_t (id INTEGER PRIMARY KEY, v TEXT NOT NULL); "
                              + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 400) "
                              + "INSERT INTO rows_t (id, v) SELECT i, hex(randomblob(150)) FROM n; "
                              + "PRAGMA auto_vacuum=NONE; VACUUM;";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        return path;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static bool Listening(int port)
    {
        using var c = new TcpClient();
        try { return c.ConnectAsync(IPAddress.Loopback, port).Wait(TimeSpan.FromSeconds(3)) && c.Connected; }
        catch (AggregateException) { return false; }
        catch (SocketException) { return false; }
    }

    private sealed class Recorder : IHostedService
    {
        private readonly string _name;
        private readonly ConcurrentQueue<string> _order;
        public Recorder(string name, ConcurrentQueue<string> order) { _name = name; _order = order; }
        public Task StartAsync(CancellationToken cancellationToken) { _order.Enqueue(_name); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>The base shape: the start block started as an ordinary hosted service, no rewrite before it.</summary>
    private sealed class BlockOnly : IHostedService
    {
        private readonly IServiceProvider _sp;
        private readonly Action<IServiceProvider> _block;
        public BlockOnly(IServiceProvider sp, Action<IServiceProvider> block) { _sp = sp; _block = block; }
        public Task StartAsync(CancellationToken cancellationToken) { _block(_sp); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// SV1 and SV2 on a built host. Mutants: MH11 (the start service appended instead of inserted first) turns the order
    /// red; MH2' (the step skips its VACUUM) and MH4' on the service shape (the block before the step) turn the mode red.
    /// </summary>
    [Fact]
    public async Task SV1_SV2_the_start_service_ends_the_rewrite_before_any_other_hosted_service_or_Kestrel_starts()
    {
        var dir = Path.Combine(_root, "install");
        Directory.CreateDirectory(dir);
        var path = MakeNoneStore(dir);
        Assert.Equal(0, Mode(path));
        SqliteConnection.ClearAllPools();

        var order = new ConcurrentQueue<string>();
        long modeAtBlock = -1;
        bool? listeningAtBlock = null;
        var port = FreePort();
        Action<IServiceProvider> block = _ =>
        {
            order.Enqueue("start-block");
            modeAtBlock = Mode(path);
            SqliteConnection.ClearAllPools();
            listeningAtBlock = Listening(port);
        };

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = dir, EnvironmentName = "Production" });
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();
        // AddSingleton, not AddHostedService: AddHostedService is TryAddEnumerable and would drop the second Recorder.
        builder.Services.AddSingleton<IHostedService>(_ => new Recorder("added-before", order));
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        var log = new Serilog.LoggerConfiguration().CreateLogger();
        if (RegisterMethod != null) RegisterMethod.Invoke(null, new object[] { builder.Services, dir, log, block });
        else builder.Services.AddSingleton<IHostedService>(sp => new BlockOnly(sp, block));
        builder.Services.AddSingleton<IHostedService>(_ => new Recorder("added-after", order));

        await using var app = builder.Build();
        app.MapGet("/", () => "ok");
        var hosted = app.Services.GetServices<IHostedService>().Select(h => h.GetType().Name).ToList();
        var concurrent = app.Services.GetRequiredService<IOptions<HostOptions>>().Value.ServicesStartConcurrently;
        _out.WriteLine($"start service: {(StartService == null ? "ABSENT (base)" : "present")}; hosted services in start order: {string.Join(", ", hosted)}; "
                       + $"ServicesStartConcurrently={concurrent}");

        await app.StartAsync();
        bool listeningAfter;
        try { listeningAfter = Listening(port); }
        finally { await app.StopAsync(); }
        _out.WriteLine($"start order: {string.Join(", ", order)}; auto_vacuum when the start block ran: {modeAtBlock}; "
                       + $"Kestrel listening then: {listeningAtBlock}; after the start: {listeningAfter}");

        Assert.True(modeAtBlock == 2, $"SV1: the start block ran while the store still read auto_vacuum={modeAtBlock}: the rewrite did not end before it");
        Assert.True(listeningAtBlock == false, "SV1: Kestrel was already listening when the start block ran");
        Assert.True(listeningAfter, "the probe is not meaningful: Kestrel was not listening after the start either");
        Assert.Equal(new[] { "start-block", "added-before", "added-after" }, order.ToArray());
        Assert.Equal("StoreFormatStartService", hosted[0]);
        Assert.False(concurrent, "SV2: hosted services must start one after another");
    }
}
