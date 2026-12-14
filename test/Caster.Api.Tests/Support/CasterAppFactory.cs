// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

// The run-wide factory with the template's step 1B: Caster's Program.Main always runs InitializeDatabase,
// so the host is given a throwaway database of its own. One hub (ProjectHub), one IHttpClientFactory
// (Player VM API, identity and GitLab clients), and four hosted services.

using System;
using System.Collections.Generic;
using Caster.Api.Data;
using Caster.Api.Hubs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Sdk;

namespace Caster.Api.Tests.Support;

/// <summary>
/// Hosts <c>Caster.Api</c> in process over <c>TestServer</c>, so that tests drive the real application: the
/// real <c>Startup</c>, the real middleware chain, the real MediatR handlers and validators, the real
/// authorization stack and the real claims transformer.
/// </summary>
/// <remarks>
/// <para>
/// One instance serves the whole run, declared in <c>AssemblyFixtures.cs</c>. Everything the application
/// registers as a singleton is therefore shared by every test, which is what
/// <see cref="TestConfiguration"/>'s claims-caching entry and the per-test database routing
/// (<c>AddTestDatabase</c>) exist to deal with.
/// </para>
/// <para>
/// <c>Program.CreateWebHostBuilder</c> matches neither convention <c>HostFactoryResolver</c> looks for, so
/// <c>WebApplicationFactory</c> runs <c>Program.Main</c> on a background thread, and <c>Main</c> runs
/// <c>InitializeDatabase</c> (migrate, then seed from <c>SeedData</c>) before the host would start. Caster
/// has no switch that skips it, so <c>ConnectionStrings:PostgreSQL</c> names a database cloned from the
/// migrated template for this host alone; migrating it is a no-op and the shipped <c>SeedData</c> is empty.
/// Requests never use it: <c>AddTestDatabase</c> routes each one to its test's database.
/// </para>
/// <para>
/// Only three things are not the application's own: token validation (<see cref="TestAuthHandler"/>), the
/// context registration (<c>AddTestDatabase</c>), and the collaborators that leave the process (the hub
/// context, outbound HTTP, the hosted services). This factory makes the first two calls and records the
/// hub; the base factory removes the hosted services, answers every outbound request from
/// <c>OutboundHttp</c>, builds the host once, and routes the host's log lines to the output of the test
/// whose request wrote them.
/// </para>
/// </remarks>
public class CasterAppFactory(IMessageSink diagnostics) : CrucibleApiFactory<Program>(diagnostics)
{
    /// <summary>The configuration layered over <c>appsettings.json</c>: <see cref="TestConfiguration.Values"/>.</summary>
    protected virtual IDictionary<string, string> Configuration => TestConfiguration.Values;

    /// <summary>The throwaway database <c>Program.Main</c>'s <c>InitializeDatabase</c> migrates (step 1B).</summary>
    protected virtual ITestDatabaseSession<CasterContext> HostSession() => DatabaseFixture.HostSession();

    /// <summary>
    /// Whether disposing this factory deletes <see cref="TestConfiguration"/>'s Terraform directories, which
    /// every host of the process shares: only the run-wide host, which outlives the others, does.
    /// </summary>
    protected virtual bool RemovesTerraformDirectories => true;

    /// <summary>
    /// The "gitlab" client's base address, which <c>AddHttpClient</c> configures and replacing the factory
    /// would otherwise drop: <c>GitlabRepositoryService</c>'s urls are relative to it.
    /// </summary>
    protected override IReadOnlyDictionary<string, Uri> HttpClientBaseAddresses { get; } =
        new Dictionary<string, Uri> { ["gitlab"] = new(TestConfiguration.GitlabApiUrl) };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // The base removes the hosted services (FileVersionScrubService, PlayerSyncService, ImageTagService
        // and RunQueueService start in the background and reach for databases and services no test owns).
        // IRunQueueService stays registered, so a created run is queued and never executed. The handlers the
        // queue would run, RunAddedHandler and ApplyAddedHandler, take DbContextOptions<CasterContext>, which
        // AddTestDatabase removes, so this host cannot build them.
        base.ConfigureWebHost(builder);

        // Production, so the developer exception page stays off and ExceptionMiddleware answers as it does
        // in a deployment: a 500's body carries the exception message as its detail, not the stack trace.
        builder.UseEnvironment("Production");

        // Step 1B: Main's InitializeDatabase migrates and seeds this database. See the remarks above.
        builder.UseSetting("ConnectionStrings:PostgreSQL", HostSession().ConnectionString);

        builder.ConfigureAppConfiguration(configuration =>
            configuration.AddInMemoryCollection(Configuration));

        builder.ConfigureTestServices(services =>
        {
            services.AddTestAuthentication();

            // InitializeDatabase resolves the context from a scope of its own, outside any request. Until
            // the host has started, such a resolution gets the host's own database, over that session's
            // own services, so the seed's entity events never reach the real handlers or a recorder;
            // afterwards it throws, so a stray resolution outside a request still fails loudly.
            services.AddTestDatabase<CasterContext>(() => HasStarted ? null : HostSession());

            services.AddHubRecorder(Hub<ProjectHub>());
        });
    }

    public override async System.Threading.Tasks.ValueTask DisposeAsync()
    {
        await base.DisposeAsync();

        if (RemovesTerraformDirectories)
        {
            TestConfiguration.RemoveTerraformDirectories();
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (disposing && RemovesTerraformDirectories)
        {
            TestConfiguration.RemoveTerraformDirectories();
        }
    }
}
