// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

﻿using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Caster.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Add_UseAi_And_ViewAiCosts_Permissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Append instead of replacing, so a role an administrator has edited keeps its changes. UseAi (26) goes to every
            // system role that can create, edit or manage projects (CreateProjects 0, EditProjects 2, ManageProjects 3), seeded
            // or not, so nothing changes until an administrator removes it. Administrator holds every permission, and no role
            // is given ViewAiCosts (27): it is budget information, granted on purpose.
            migrationBuilder.Sql(@"UPDATE system_roles SET permissions = array_append(permissions, 26)
                WHERE permissions && ARRAY[0, 2, 3] AND NOT (26 = ANY(permissions));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"UPDATE system_roles SET permissions = array_remove(array_remove(permissions, 26), 27);");
        }
    }
}
