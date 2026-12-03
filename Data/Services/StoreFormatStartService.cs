/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// bundle-history-stores-honest): FIRST the store start step (<see cref="SqliteCipherHelper.ConvertStoresAtStart"/>),
    /// THEN the host's start block (licence, lease, engines),
    /// which <see cref="WindowsServiceHost"/>.RunServer hands in. It is the FIRST hosted service, so it runs inside
    /// <c>app.Run()</c> after the SCM has been told the service is running (the rewrite can take ~25 s on a 500 MB store),
    /// and it finishes before any other hosted service starts, including the web host's own, so Kestrel serves no request
    /// and no engine writes while a store is rewritten.
    ///
    /// <para>The store start step does two things. A store file not yet auto_vacuum INCREMENTAL is rewritten once. A file
    /// already there is tested: one that holds free pages must return them, and one that cannot is rewritten as a repair
    /// (lane governance-history-repair-at-start; census
    /// <c>StoreRepairAtStartTests.X1_every_registry_store_is_tested_for_page_return</c>).</para>
    ///
    /// <para>INVARIANT (SV1, SV2, SV4): registered only through <see cref="Register"/>, which inserts it at index 0 of the
    /// service collection and keeps hosted services starting one after another; nothing in the service host starts a store
    /// writer outside it. Guards: <c>StoreFormatStartServiceTests</c> (SV1, SV2: the built host's order and the call order
    /// inside StartAsync) and <c>StoreFormatStartOrderCensusTests</c> (SV1 and SV4 over RunServer's IL). The desktop host
    /// does not use it: it runs the step before <c>BuildServiceProvider</c> (row S1, same census).</para>
    /// </summary>
    internal sealed class StoreFormatStartService : IHostedService
    {
        private readonly IServiceProvider _services;
        private readonly string _dataDirectory;
        private readonly Serilog.ILogger _log;
        private readonly Action<IServiceProvider> _startWorkers;

        private StoreFormatStartService(IServiceProvider services, string dataDirectory, Serilog.ILogger log,
            Action<IServiceProvider> startWorkers)
        {
            _services = services;
            _dataDirectory = dataDirectory;
            _log = log;
            _startWorkers = startWorkers;
        }

        /// <summary>
        /// Registers the start service as the FIRST hosted service (index 0, so a hosted service the framework or a
        /// caller added earlier still starts after it) and keeps hosted services starting sequentially. Call before
        /// <c>WebApplicationBuilder.Build()</c>, which appends the web host's own hosted service.
        /// </summary>
        internal static void Register(IServiceCollection services, string dataDirectory, Serilog.ILogger log,
            Action<IServiceProvider> startWorkers)
        {
            services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(
                sp => new StoreFormatStartService(sp, dataDirectory, log, startWorkers)));
            services.Configure<HostOptions>(o => o.ServicesStartConcurrently = false);
        }

        /// <summary>(1) the store start step (the one-time rewrite, the page-return test and the repair), which never
        /// throws; (2) the start block, whose exception fails the start exactly
        /// as it did when it ran before <c>app.Run()</c> (RunServer's catch and finally stop what was started).</summary>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            SqliteCipherHelper.ConvertStoresAtStart(_dataDirectory, _log);
            _startWorkers(_services);
            return Task.CompletedTask;
        }

        /// <summary>Nothing to stop here: RunServer's ApplicationStopping hook and its finally stop the engines and
        /// release the lease the start block took (stop symmetry, ServiceHostParityTests).</summary>
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
