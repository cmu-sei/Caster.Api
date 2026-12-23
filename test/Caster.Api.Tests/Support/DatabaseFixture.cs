// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

// Caster's migrations live in the Caster.Api assembly beside CasterContext, so no MigrationsAssembly is
// named. Program.Main has no switch that skips InitializeDatabase, so the host gets a database of its own
// (the run-wide factory's step 1B, HostSession).

using System;
using System.Threading.Tasks;
using Caster.Api.Data;
using Xunit;

namespace Caster.Api.Tests.Support;

/// <summary>
/// Owns the PostgreSQL database for the whole test run: starts it on first use and hands out an isolated
/// session per test.
/// </summary>
/// <remarks>
/// PostgreSQL exercises production's actual database, including the <c>if (Database.IsNpgsql())</c>
/// branch of <c>CasterContext.OnModelCreating</c> and the real migration history. A usable Docker daemon
/// is therefore required by every test that takes a database. The mechanics are the shared
/// <see cref="PostgresTestDatabase{TContext}"/>.
/// </remarks>
public sealed class DatabaseFixture : IAsyncLifetime, ITestDatabaseSessionSource<CasterContext>
{
    private static readonly PostgresTestDatabase<CasterContext> _database = new(new()
    {
        Name = "caster",
        TestAssembly = "Caster.Api.Tests",
        CreateContext = CasterContextFactory.CreateContext,
        CreateServices = CasterContextFactory.CreateServices
    });

    /// <summary>
    /// The database <see cref="CasterAppFactory"/> hands to <c>Program.Main</c>, whose
    /// <c>InitializeDatabase</c> migrates (a no-op on a clone of the template) and seeds it. Created on first
    /// call and blocking, inside <c>ConfigureWebHost</c>, which runs when the first test uses the host, so
    /// tests that need no database still run without Docker. Never dropped: the container goes at the end.
    /// </summary>
    public static ITestDatabaseSession<CasterContext> HostSession() => _database.HostSession();

    /// <summary>
    /// The host database of <see cref="GitlabSourceAppFactory"/>, a second host, which runs
    /// <c>InitializeDatabase</c> too and so gets a clone of its own, made the same way. Dropped and its services
    /// disposed with the fixture, after that host has gone (a class fixture goes before the assembly's).
    /// </summary>
    private static readonly Lazy<Task<ITestDatabaseSession<CasterContext>>> _gitlabSourceHost =
        new(() => _database.BeginSessionAsync());

    public static ITestDatabaseSession<CasterContext> GitlabSourceHostSession() => _gitlabSourceHost.Value.GetAwaiter().GetResult();

    /// <summary>The host databases of <see cref="SharedSourcesAppFactory"/> and <see cref="RestrictingSharedSourcesAppFactory"/>.</summary>
    private static readonly Lazy<Task<ITestDatabaseSession<CasterContext>>> _sharedSourcesHost =
        new(() => _database.BeginSessionAsync());

    private static readonly Lazy<Task<ITestDatabaseSession<CasterContext>>> _restrictingHost =
        new(() => _database.BeginSessionAsync());

    public static ITestDatabaseSession<CasterContext> SharedSourcesHostSession() => _sharedSourcesHost.Value.GetAwaiter().GetResult();

    public static ITestDatabaseSession<CasterContext> RestrictingHostSession() => _restrictingHost.Value.GetAwaiter().GetResult();

    /// <summary>The host database of <see cref="AiAppFactory"/>, a third host, cloned in the same way.</summary>
    private static readonly Lazy<Task<ITestDatabaseSession<CasterContext>>> _aiHost =
        new(() => _database.BeginSessionAsync());

    public static ITestDatabaseSession<CasterContext> AiHostSession() => _aiHost.Value.GetAwaiter().GetResult();

    /// <summary>Nothing to do here: the container starts on the first request for a session.</summary>
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public Task<ITestDatabaseSession<CasterContext>> BeginSessionAsync() => _database.BeginSessionAsync();

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var host in new[] { _gitlabSourceHost, _sharedSourcesHost, _restrictingHost })
            {
                if (host.IsValueCreated && host.Value.IsCompletedSuccessfully)
                {
                    await (await host.Value).DisposeAsync();
                }
            }
        }
        finally
        {
            await _database.DisposeAsync();
        }
    }
}
