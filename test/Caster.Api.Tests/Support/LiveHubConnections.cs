// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

namespace Caster.Api.Tests.Support;

/// <summary>
/// Runs the test classes that hold real <see cref="Caster.Api.Hubs.ProjectHub"/> connections to the shared
/// <see cref="CasterAppFactory"/> host with no other test beside them. Every test's requests reach that one host,
/// each over its own database, and some changes re-check every connection on it (a group renamed or deleted, a
/// system role changed). Made by a test running alongside, such a change re-checks these classes' connections
/// against that test's database, where their users and projects don't exist, and takes their subscriptions away.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class LiveHubConnections
{
    public const string Name = "Live hub connections";
}
