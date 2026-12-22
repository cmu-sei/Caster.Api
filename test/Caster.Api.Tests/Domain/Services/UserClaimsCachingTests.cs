// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Caster.Api.Domain.Models;
using Caster.Api.Domain.Services;
using Caster.Api.Infrastructure.Authorization;
using Caster.Api.Infrastructure.Options;
using Caster.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Caster.Api.Tests.Domain.Services;

/// <summary>
/// Cached permissions aren't used once a change that can take permissions away has been made, whenever they
/// were stored: the change may not clear them, as for members of a group through their token.
/// </summary>
public class UserClaimsCachingTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly ClaimsTransformationOptions Caching = new() { EnableCaching = true, CacheExpirationSeconds = 60 };

    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    /// <summary>A counter that reports one change between its first and second read, as if one was made while permissions were read.</summary>
    private sealed class ChangedWhileReading : PermissionChangeCounter
    {
        private long _reads;

        public override long Generation => _reads++ == 0 ? 0 : 1;
    }

    private async Task<string[]> Permissions(User user, PermissionChangeCounter changes)
    {
        await using var context = NewContext();
        var token = new ClaimsPrincipalBuilder().WithUserId(user.Id).Build();
        var principal = await new UserClaimsService(context, _cache, Caching, changes).AddUserClaims(token, update: false);

        return [.. principal.Claims.Where(x => x.Type == AuthorizationConstants.PermissionsClaimType).Select(x => x.Value)];
    }

    private async Task<User> UserWithRole(SystemRole role)
    {
        var user = TestData.User(roleId: role.Id);
        await Seed(role, user);
        return user;
    }

    private async Task TakeRoleAway(User user)
    {
        await using var context = NewContext();
        await context.Users.Where(x => x.Id == user.Id).ExecuteUpdateAsync(x => x.SetProperty(u => u.RoleId, (System.Guid?)null), Ct);
    }

    [Fact]
    public async Task Cached_permissions_are_used_while_nothing_changes()
    {
        var changes = new PermissionChangeCounter();
        var user = await UserWithRole(TestData.SystemRole(permissions: [SystemPermission.ViewProjects]));
        await Permissions(user, changes);

        await TakeRoleAway(user);

        Assert.Contains(nameof(SystemPermission.ViewProjects), await Permissions(user, changes));
    }

    [Fact]
    public async Task Permissions_cached_before_a_change_are_not_used_after_it()
    {
        var changes = new PermissionChangeCounter();
        var user = await UserWithRole(TestData.SystemRole(permissions: [SystemPermission.ViewProjects]));
        await Permissions(user, changes);

        await TakeRoleAway(user);
        changes.Changed();

        Assert.DoesNotContain(nameof(SystemPermission.ViewProjects), await Permissions(user, changes));
    }

    [Fact]
    public async Task Permissions_read_across_a_change_are_not_cached()
    {
        var user = await UserWithRole(TestData.SystemRole(permissions: [SystemPermission.ViewProjects]));

        await Permissions(user, new ChangedWhileReading());

        Assert.Equal(0, _cache.Count);
    }
}
