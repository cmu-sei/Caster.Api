// Copyright 2021 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Caster.Api.Data;
using Caster.Api.Domain.Models;
using Caster.Api.Infrastructure.Extensions;
using Caster.Api.Infrastructure.Authorization;
using Caster.Api.Infrastructure.Options;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using System.Text.RegularExpressions;

namespace Caster.Api.Domain.Services
{
    public interface IUserClaimsService
    {
        Task<ClaimsPrincipal> AddUserClaims(ClaimsPrincipal principal, bool update);
        Task<ClaimsPrincipal> GetClaimsPrincipal(Guid userId, bool setAsCurrent);
        Task<ClaimsPrincipal> RefreshClaims(Guid userId);
        ClaimsPrincipal GetCurrentClaimsPrincipal();
        void SetCurrentClaimsPrincipal(ClaimsPrincipal principal);
    }

    public class UserClaimsService : IUserClaimsService
    {
        private readonly CasterContext _context;
        private readonly ClaimsTransformationOptions _options;
        private IMemoryCache _cache;
        private readonly PermissionChangeCounter _changes;
        private ClaimsPrincipal _currentClaimsPrincipal;

        public UserClaimsService(CasterContext context, IMemoryCache cache, ClaimsTransformationOptions options, PermissionChangeCounter changes = null)
        {
            _context = context;
            _options = options;
            _cache = cache;
            _changes = changes;
        }

        /// <summary>
        /// A user's cached permissions, with the <see cref="PermissionChangeCounter.Generation"/> read before
        /// they were. An entry from before the latest change is not used: a change can take permissions away
        /// from users whose entries it doesn't clear, such as members of a group through their token.
        /// </summary>
        private sealed record CachedClaims(long? Generation, List<Claim> Claims);

        public async Task<ClaimsPrincipal> AddUserClaims(ClaimsPrincipal principal, bool update)
        {
            List<Claim> claims = null;
            var identity = (ClaimsIdentity)principal.Identity;
            var userId = principal.GetId();

            if (_cache.TryGetValue(userId, out CachedClaims cached) && cached.Generation == _changes?.Generation)
            {
                claims = cached.Claims;
            }

            // Don't use cached claims if given a new token and we are using roles or groups from the token
            if (claims != null && (_options.UseGroupsFromIdP || _options.UseRolesFromIdP))
            {
                var cachedTokenId = claims.FirstOrDefault(x => x.Type == JwtRegisteredClaimNames.Jti)?.Value;
                var newTokenId = identity.Claims.FirstOrDefault(x => x.Type == JwtRegisteredClaimNames.Jti)?.Value;

                if (newTokenId != cachedTokenId)
                {
                    claims = null;
                }
            }

            if (claims == null)
            {
                // Read before the permissions: an entry stored after a change made meanwhile is then never used.
                var generation = _changes?.Generation;
                claims = [];
                var user = await ValidateUser(userId, principal.FindFirst("name")?.Value, update);

                if (user != null)
                {
                    var jtiClaim = identity.Claims.Where(x => x.Type == JwtRegisteredClaimNames.Jti).FirstOrDefault();

                    if (jtiClaim is not null)
                    {
                        claims.Add(new Claim(jtiClaim.Type, jtiClaim.Value));
                    }

                    claims.AddRange(await GetPermissionClaims(userId, principal));

                    if (_options.EnableCaching && _changes?.Generation == generation)
                    {
                        _cache.Set(userId, new CachedClaims(generation, claims), new MemoryCacheEntryOptions().SetAbsoluteExpiration(TimeSpan.FromSeconds(_options.CacheExpirationSeconds)));
                    }
                }
            }

            addNewClaims(identity, claims);
            return principal;
        }

        public async Task<ClaimsPrincipal> GetClaimsPrincipal(Guid userId, bool setAsCurrent)
        {
            ClaimsIdentity identity = new ClaimsIdentity();
            identity.AddClaim(new Claim("sub", userId.ToString()));
            ClaimsPrincipal principal = new ClaimsPrincipal(identity);

            principal = await AddUserClaims(principal, false);

            if (setAsCurrent || _currentClaimsPrincipal.GetId() == userId)
            {
                _currentClaimsPrincipal = principal;
            }

            return principal;
        }

        public async Task<ClaimsPrincipal> RefreshClaims(Guid userId)
        {
            _cache.Remove(userId);
            return await GetClaimsPrincipal(userId, false);
        }

        public ClaimsPrincipal GetCurrentClaimsPrincipal()
        {
            return _currentClaimsPrincipal;
        }

        public void SetCurrentClaimsPrincipal(ClaimsPrincipal principal)
        {
            _currentClaimsPrincipal = principal;
        }

        private async Task<User> ValidateUser(Guid subClaim, string nameClaim, bool update)
        {
            var user = await _context.Users
                .Where(u => u.Id == subClaim)
                .FirstOrDefaultAsync();

            var anyUsers = await _context.Users.AnyAsync();

            if (update)
            {
                if (user == null)
                {
                    user = new User
                    {
                        Id = subClaim,
                        Name = nameClaim ?? "Anonymous"
                    };

                    _context.Users.Add(user);
                }
                else
                {
                    if (nameClaim != null && user.Name != nameClaim)
                    {
                        user.Name = nameClaim;
                        _context.Update(user);
                    }
                }

                try
                {
                    await _context.SaveChangesAsync();
                }
                catch (Exception) { }
            }

            return user;
        }

        private async Task<IEnumerable<Claim>> GetPermissionClaims(Guid userId, ClaimsPrincipal principal)
        {
            List<Claim> claims = new();

            var tokenRoleNames = _options.UseRolesFromIdP ?
                this.GetClaimsFromToken(principal, _options.RolesClaimPath).Select(x => x.ToLower()) :
                [];

            var roles = await _context.SystemRoles
                .Where(x => tokenRoleNames.Contains(x.Name.ToLower()))
                .ToListAsync();

            var userRole = await _context.Users
                .Where(x => x.Id == userId)
                .Select(x => x.Role)
                .FirstOrDefaultAsync();

            if (userRole != null)
            {
                roles.Add(userRole);
            }

            roles = roles.Distinct().ToList();

            foreach (var role in roles)
            {
                List<string> permissions;

                if (role.AllPermissions)
                {
                    permissions = Enum.GetValues<SystemPermission>().Select(x => x.ToString()).ToList();
                }
                else
                {
                    permissions = SystemPermissionImplications.Expand(role.Permissions).Select(x => x.ToString()).ToList();
                }

                foreach (var permission in permissions)
                {
                    if (!claims.Any(x => x.Type == AuthorizationConstants.PermissionsClaimType &&
                        x.Value == permission))
                    {
                        claims.Add(new Claim(AuthorizationConstants.PermissionsClaimType, permission));
                    }
                    ;
                }
            }

            var groupNames = _options.UseGroupsFromIdP ?
                this.GetClaimsFromToken(principal, _options.GroupsClaimPath).Select(x => x.ToLower()) :
                [];

            var groupIds = await _context.Groups
                .Where(x => x.Memberships.Any(y => y.UserId == userId) || groupNames.Contains(x.Name.ToLower()))
                .Select(x => x.Id)
                .ToListAsync();

            // Get Project Permissions: the user's (and their groups') memberships of each project,
            // and of each project's group, merged into exactly one claim per project, since a
            // project's claim is looked up by its first match.
            var projectMemberships = await _context.ProjectMemberships
                .Where(x => x.UserId == userId || (x.GroupId.HasValue && groupIds.Contains(x.GroupId.Value)))
                .Select(x => new { x.ProjectId, x.Role.AllPermissions, x.Role.Permissions })
                .ToListAsync();

            var projectGroupMemberships = await _context.ProjectGroupMemberships
                .Where(x => x.UserId == userId || (x.GroupId.HasValue && groupIds.Contains(x.GroupId.Value)))
                .Select(x => new
                {
                    x.ProjectGroupId,
                    x.Role.AllPermissions,
                    x.Role.Permissions,
                    ProjectIds = x.ProjectGroup.Projects.Select(p => p.Id).ToList()
                })
                .ToListAsync();

            var projectPermissions = new Dictionary<Guid, HashSet<ProjectPermission>>();

            void Grant(Guid projectId, bool all, IEnumerable<ProjectPermission> permissions)
            {
                if (!projectPermissions.TryGetValue(projectId, out var granted))
                {
                    granted = [];
                    projectPermissions[projectId] = granted;
                }

                granted.UnionWith(all ? Enum.GetValues<ProjectPermission>() : permissions ?? []);
            }

            foreach (var membership in projectMemberships)
            {
                Grant(membership.ProjectId, membership.AllPermissions, membership.Permissions);
            }

            foreach (var membership in projectGroupMemberships)
            {
                foreach (var projectId in membership.ProjectIds)
                {
                    Grant(projectId, membership.AllPermissions, membership.Permissions);
                }
            }

            foreach (var (projectId, permissions) in projectPermissions)
            {
                var permissionsClaim = new ProjectPermissionsClaim
                {
                    ProjectId = projectId,
                    Permissions = permissions.ToArray()
                };

                claims.Add(new Claim(AuthorizationConstants.ProjectPermissionsClaimType, permissionsClaim.ToString()));
            }

            // Project group permissions: every member sees the group; a manager (a role with
            // AllPermissions or ManageProject) manages its memberships and projects.
            foreach (var group in projectGroupMemberships.GroupBy(x => x.ProjectGroupId))
            {
                var manager = group.Any(x => x.AllPermissions || (x.Permissions?.Contains(ProjectPermission.ManageProject) ?? false));
                var permissionsClaim = new ProjectGroupPermissionsClaim
                {
                    ProjectGroupId = group.Key,
                    Permissions = manager
                        ? [ProjectGroupPermission.ViewProjectGroup, ProjectGroupPermission.ManageMembership, ProjectGroupPermission.ManageProjects]
                        : [ProjectGroupPermission.ViewProjectGroup]
                };

                claims.Add(new Claim(AuthorizationConstants.ProjectGroupPermissionsClaimType, permissionsClaim.ToString()));
            }

            // Get Group Permissions for Groups the user is a Manager of
            var managedGroupIds = await _context.GroupMemberships
                .Where(x => x.UserId == userId && x.Role == GroupMembershipRole.Manager)
                .Select(x => x.GroupId)
                .ToListAsync();

            foreach (var groupId in managedGroupIds)
            {
                var permissionsClaim = new GroupPermissionsClaim
                {
                    GroupId = groupId,
                    Permissions = [GroupPermission.ManageMembership]
                };

                claims.Add(new Claim(AuthorizationConstants.GroupPermissionsClaimType, permissionsClaim.ToString()));
            }

            return claims;
        }

        private string[] GetClaimsFromToken(ClaimsPrincipal principal, string claimPath)
        {
            if (string.IsNullOrEmpty(claimPath))
            {
                return [];
            }

            // Name of the claim to insert into the token. This can be a fully qualified name like 'address.street'.
            // In this case, a nested json object will be created. To prevent nesting and use dot literally, escape the dot with backslash (\.).
            var pathSegments = Regex.Split(claimPath, @"(?<!\\)\.").Select(s => s.Replace("\\.", ".")).ToArray();

            var tokenClaim = principal.Claims.Where(x => x.Type == pathSegments.First()).FirstOrDefault();

            if (tokenClaim == null)
            {
                return [];
            }

            return tokenClaim.ValueType switch
            {
                ClaimValueTypes.String => [tokenClaim.Value],
                JsonClaimValueTypes.Json => ExtractJsonClaimValues(tokenClaim.Value, pathSegments.Skip(1)),
                _ => []
            };
        }

        private string[] ExtractJsonClaimValues(string json, IEnumerable<string> pathSegments)
        {
            List<string> values = new();
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement currentElement = doc.RootElement;

                foreach (var segment in pathSegments)
                {
                    if (!currentElement.TryGetProperty(segment, out JsonElement propertyElement))
                    {
                        return [];
                    }

                    currentElement = propertyElement;
                }

                if (currentElement.ValueKind == JsonValueKind.Array)
                {
                    values.AddRange(currentElement.EnumerateArray()
                        .Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString()));
                }
                else if (currentElement.ValueKind == JsonValueKind.String)
                {
                    values.Add(currentElement.GetString());
                }
            }
            catch (JsonException)
            {
                // Handle invalid JSON format
            }

            return values.ToArray();
        }

        private void addNewClaims(ClaimsIdentity identity, List<Claim> claims)
        {
            var newClaims = new List<Claim>();
            claims.ForEach(delegate (Claim claim)
            {
                if (!identity.Claims.Any(identityClaim => identityClaim.Type == claim.Type))
                {
                    newClaims.Add(claim);
                }
            });
            identity.AddClaims(newClaims);
        }
    }
}
