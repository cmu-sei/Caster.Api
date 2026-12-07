// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Threading;

namespace Caster.Api.Infrastructure.Authorization;

/// <summary>
/// Counts changes that can take permissions away from users whose cached permissions aren't cleared by
/// them, such as members of a group through their identity provider's token. Permissions read before a
/// change must not be cached after it, however long reading them took.
/// </summary>
public class PermissionChangeCounter
{
    private long _generation;

    /// <summary>Changes so far. Read it before reading permissions, and compare before caching them.</summary>
    public virtual long Generation => Interlocked.Read(ref _generation);

    public void Changed() => Interlocked.Increment(ref _generation);
}
