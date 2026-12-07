// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Caster.Api.Domain.Services;
using Caster.Api.Infrastructure.Authorization;
using Caster.Api.Infrastructure.Options;
using Caster.Api.Tests.Support;
using Microsoft.Extensions.Caching.Memory;

namespace Caster.Api.Tests.Domain.Services;

/// <summary>
/// Permissions read before a change that takes some away aren't cached after it, however long reading them
/// took: the cache would otherwise hold them for a whole lifetime after the change.
/// </summary>
public class UserClaimsCachingTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly ClaimsTransformationOptions Caching = new() { EnableCaching = true, CacheExpirationSeconds = 60 };

    /// <summary>A counter that reports one change between its first and second read, as if one was made while permissions were read.</summary>
    private sealed class ChangedWhileReading : PermissionChangeCounter
    {
        private long _reads;

        public override long Generation => _reads++ == 0 ? 0 : 1;
    }

    private async Task<bool> Cached(PermissionChangeCounter changes)
    {
        var user = TestData.User();
        await Seed(user);
        await using var context = NewContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var token = new ClaimsPrincipalBuilder().WithUserId(user.Id).Build();

        await new UserClaimsService(context, cache, Caching, changes).AddUserClaims(token, update: false);

        return cache.TryGetValue(user.Id, out List<Claim> _);
    }

    [Fact]
    public async Task Permissions_read_while_nothing_changed_are_cached()
    {
        Assert.True(await Cached(new PermissionChangeCounter()));
    }

    [Fact]
    public async Task Permissions_read_across_a_change_are_not_cached()
    {
        Assert.False(await Cached(new ChangedWhileReading()));
    }
}
