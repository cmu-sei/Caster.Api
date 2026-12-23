// Copyright 2021 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Caster.Api.Data;
using Caster.Api.Domain.Services;
using Caster.Api.Domain.Services.Inventory;
using Caster.Api.Domain.Services.Terraform;
using Caster.Api.Extensions;
using Caster.Api.Features.Files;
using Caster.Api.Features.Shared;
using Caster.Api.Features.Shared.Behaviors;
using Caster.Api.Features.Shared.Services;
using Caster.Api.Hubs;
using Caster.Api.Infrastructure.Authorization;
using Caster.Api.Infrastructure.ClaimsTransformers;
using Caster.Api.Infrastructure.Exceptions.Middleware;
using Caster.Api.Infrastructure.Extensions;
using Crucible.Common.EntityEvents.Extensions;
using Caster.Api.Infrastructure.Identity;
using Caster.Api.Infrastructure.Options;
using Caster.Api.Infrastructure.Serialization;
using FluentValidation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Crucible.Common.ServiceDefaults;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

[assembly: ApiController]
namespace Caster.Api
{
    public class Startup
    {
        public IConfiguration Configuration { get; }

        private readonly AuthorizationOptions _authOptions = new AuthorizationOptions();
        private readonly ClientOptions _clientOptions = new ClientOptions();
        private readonly TerraformOptions _terraformOptions = new TerraformOptions();
        private readonly IWebHostEnvironment _env;
        private string _pathbase;
        private const string _routePrefix = "api";

        public Startup(IConfiguration configuration, IWebHostEnvironment env)
        {
            _env = env;
            Configuration = configuration;
            Configuration.GetSection("Authorization").Bind(_authOptions);
            Configuration.GetSection("Client").Bind(_clientOptions);
            Configuration.GetSection("Terraform").Bind(_terraformOptions);
            _pathbase = Configuration["PathBase"] ?? "";
        }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddSingleton<HostedServiceHealthCheck>();
            services.AddHealthChecks()
                .AddCheck<HostedServiceHealthCheck>(
                    "service_responsive",
                    failureStatus: HealthStatus.Unhealthy,
                    tags: new[] { "live" });

            services.AddEventPublishingDbContextFactory<CasterContext>((serviceProvider, builder) =>
                builder.UseNpgsql(Configuration.GetConnectionString("PostgreSQL")));

            services.AddHealthChecks().AddNpgSql(Configuration.GetConnectionString("PostgreSQL"), tags: new[] { "ready", "live" });
            services.AddCors(options => options.UseConfiguredCors(Configuration.GetSection("CorsPolicy")));

            services.AddOptions()
                .Configure<TerraformOptions>(Configuration.GetSection("Terraform"))
                    .AddScoped(config => config.GetService<IOptionsMonitor<TerraformOptions>>().CurrentValue);

            services.AddOptions()
                .Configure<ClientOptions>(Configuration.GetSection("Client"))
                    .AddScoped(config => config.GetService<IOptionsMonitor<ClientOptions>>().CurrentValue);

            services.AddOptions()
                .Configure<PlayerOptions>(Configuration.GetSection("Player"))
                    .AddScoped(config => config.GetService<IOptionsMonitor<PlayerOptions>>().CurrentValue);

            services.AddOptions()
                .Configure<ClaimsTransformationOptions>(Configuration.GetSection("ClaimsTransformation"))
                    .AddScoped(config => config.GetService<IOptionsMonitor<ClaimsTransformationOptions>>().CurrentValue);

            services.AddOptions()
                .Configure<SeedDataOptions>(Configuration.GetSection("SeedData"))
                    .AddScoped(config => config.GetService<IOptionsMonitor<SeedDataOptions>>().CurrentValue);

            services.AddOptions()
                .Configure<FileVersionScrubOptions>(Configuration.GetSection("FileVersions"))
                    .AddScoped(config => config.GetService<IOptionsMonitor<FileVersionScrubOptions>>().CurrentValue);

            services.AddOptions()
                .Configure<AiOptions>(Configuration.GetSection("Ai"))
                    .AddScoped(config => config.GetService<IOptionsMonitor<AiOptions>>().CurrentValue)
                .Configure<InfrastructureOptions>(Configuration.GetSection("Infrastructure"))
                    .AddScoped(config => config.GetService<IOptionsMonitor<InfrastructureOptions>>().CurrentValue);


            services.AddMvc()
            .AddJsonOptions(options =>
            {
                // must be synced with DefaultJsonSettings.cs
                options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
                options.JsonSerializerOptions.Converters.Add(new JsonStringEnumMemberConverter());
                options.JsonSerializerOptions.Converters.Add(new OptionalGuidConverter());
                options.JsonSerializerOptions.Converters.Add(new OptionalIntConverter());
            });

            services.AddSignalR()
                .AddJsonProtocol(options =>
                {
                    // must be synced with DefaultJsonSettings.cs
                    options.PayloadSerializerOptions.PropertyNameCaseInsensitive = true;
                    options.PayloadSerializerOptions.AllowTrailingCommas = true;
                    options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumMemberConverter());
                    options.PayloadSerializerOptions.Converters.Add(new OptionalGuidConverter());
                    options.PayloadSerializerOptions.Converters.Add(new OptionalIntConverter());
                });

            services.AddSwagger(_authOptions);

            services.AddMediatR(cfg =>
            {
                cfg.RegisterServicesFromAssemblyContaining<Startup>();
                cfg.AddOpenRequestPreProcessor(typeof(ValidationBehavior<>));
            });

            // Adding Fluent Validation here so we don't get errors when requests aren't fully populated by the controller
            services.AddValidatorsFromAssemblyContaining<Startup>();

            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.Authority = _authOptions.Authority;
                    options.RequireHttpsMetadata = _authOptions.RequireHttpsMetadata;
                    options.SaveToken = true;

                    string[] validAudiences;

                    if (_authOptions.ValidAudiences != null && _authOptions.ValidAudiences.Any())
                    {
                        validAudiences = _authOptions.ValidAudiences;
                    }
                    else
                    {
                        validAudiences = _authOptions.AuthorizationScope.Split(' ');
                    }

                    options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
                    {
                        ValidateAudience = _authOptions.ValidateAudience,
                        ValidAudiences = validAudiences
                    };

                    // We have to hook the OnMessageReceived event in order to
                    // allow the JWT authentication handler to read the access
                    // token from the query string when a WebSocket or
                    // Server-Sent Events request comes in.

                    // Sending the access token in the query string is required due to
                    // a limitation in Browser APIs. We restrict it to only calls to the
                    // SignalR hub in this code.
                    // See https://docs.microsoft.com/aspnet/core/signalr/security#access-token-logging
                    // for more information about security considerations when using
                    // the query string to transmit the access token.
                    options.Events = new JwtBearerEvents
                    {
                        OnMessageReceived = context =>
                        {
                            // If the request is for our hub...
                            var path = context.HttpContext.Request.Path;
                            var accessToken = context.Request.Query["access_token"];

                            if (!string.IsNullOrEmpty(accessToken) &&
                                (path.StartsWithSegments("/hubs")))
                            {
                                // Read the token out of the query string
                                context.Token = accessToken;
                            }
                            return Task.CompletedTask;
                        }
                    };
                });

            JsonWebTokenHandler.DefaultInboundClaimTypeMap.Clear();

            services.AddAuthorizationPolicy(_authOptions);

            services.AddApiClients(_clientOptions, _terraformOptions);
            services.AddTerraformServices(_terraformOptions);
            services.AddModuleRepositoryServices();

            services.AddScoped<IClaimsTransformation, AuthorizationClaimsTransformer>();
            services.AddScoped<IUserClaimsService, UserClaimsService>();
            services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
            services.AddScoped<IIdentityResolver, IdentityResolver>();
            services.AddScoped<IGitlabRepositoryService, GitlabRepositoryService>();
            services.AddScoped<IArchiveService, ArchiveService>();
            services.AddScoped<IImportService, ImportService>();
            // each AI task's calls go to its own provider and model, Bedrock unless Ai:Models names another
            services.AddScoped<BedrockAiModelClient>();
            services.AddScoped<OpenAiModelClient>();
            services.AddScoped<IAiModelClient, AiModelRouter>();
            services.AddScoped<IAiTaskContext, AiTaskContext>();
            services.AddScoped<IAiUsageRecorder, AiUsageRecorder>();
            services.AddHttpClient(nameof(OpenAiModelClient));
            services.AddScoped<IValidationService, ValidationService>();
            services.AddScoped<ICasterAuthorizationService, AuthorizationService>();

            services.AddSingleton<IRegexService, RegexService>();
            services.AddSingleton<Domain.Services.EnvironmentSets.IApiEnvironment, Domain.Services.EnvironmentSets.ApiEnvironment>();
            services.AddSingleton<Domain.Services.EnvironmentSets.ISecretSource, Domain.Services.EnvironmentSets.SecretSource>();
            services.AddSingleton<Domain.Services.Inventory.IInfrastructureConnectionCatalog, Domain.Services.Inventory.InfrastructureConnectionCatalog>();
            services.AddScoped<Domain.Services.EnvironmentSets.IEntryValues, Domain.Services.EnvironmentSets.EntryValues>();
            services.AddScoped<Domain.Services.Terraform.ITerraformEnvironmentBuilder, Domain.Services.Terraform.TerraformEnvironmentBuilder>();
            services.AddScoped<Features.EnvironmentSets.IEnvironmentSetViews, Features.EnvironmentSets.EnvironmentSetViews>();
            services.AddScoped<Domain.Services.ModuleScopes.IModuleAccessService, Domain.Services.ModuleScopes.ModuleAccessService>();
            services.AddScoped<Features.Inventory.ProjectInventoryConnections>();
            services.AddScoped<Features.Designs.AiRunEnvironment>();
            services.AddScoped<Features.ProjectGroups.ProjectGroupAccess>();
            services.AddSingleton<Domain.Services.IAuthenticationService, Domain.Services.AuthenticationService>();
            services.AddSingleton<ILockService, LockService>();
            services.AddSingleton<IUserIdProvider, SubUserIdProvider>();
            services.AddSingleton<PermissionChangeCounter>();
            services.AddSingleton<ProjectHubConnections>();
            services.AddScoped<IHubPrincipalRefresher, HubPrincipalRefresher>();
            services.AddScoped<ProjectHubAccess>();
            services.AddSingleton<IOutputService, OutputService>();
            services.AddSingleton<IProjectPresenceTracker, ProjectPresenceTracker>();

            services.AddSingleton<IFileVersionScrubService, FileVersionScrubService>();
            services.AddSingleton<IHostedService>(x => x.GetService<IFileVersionScrubService>());

            services.AddSingleton<IPlayerSyncService, PlayerSyncService>();
            services.AddSingleton<IHostedService>(x => x.GetService<IPlayerSyncService>());

            // Order matters - ImageTagService must get registered before RunQueueService
            // or image tag validation may fail for resumed runs
            services.AddSingleton<ImageTagService>();
            services.AddSingleton<IImageTagService>(x => x.GetService<ImageTagService>());
            services.AddSingleton<IHostedService>(x => x.GetService<ImageTagService>());

            services.AddSingleton<IRunQueueService, RunQueueService>();
            services.AddSingleton<IHostedService>(x => x.GetService<IRunQueueService>());

            // Read-only infrastructure inventory. Off unless a connection sets Inventory:Enabled.
            services.AddInventoryServices();
            services.AddSingleton<InventoryService>();
            services.AddSingleton<IInventoryService>(x => x.GetService<InventoryService>());
            services.AddSingleton<IHostedService>(x => x.GetService<InventoryService>());

            services.AddScoped<IGetFileQuery, GetFileQuery>();

            services.AddSingleton<TelemetryService>();
            var metricsBuilder = services.AddOpenTelemetry()
                .WithMetrics(builder =>
                {
                    builder
                        .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("caster-api"))
                        .AddMeter
                        (
                            TelemetryService.CasterMeterName
                        )
                        .AddPrometheusExporter();
                }
            );

            // Add Crucible Common Service Defaults
            services.AddServiceDefaults(_env, Configuration, openTelemetryOptions =>
            {
                // Bind configuration from appsettings.json "OpenTelemetry" section
                var telemetrySection = Configuration.GetSection("OpenTelemetry");
                if (telemetrySection.Exists())
                {
                    telemetrySection.Bind(openTelemetryOptions);
                }

                // Add the custom meter
                openTelemetryOptions.CustomMeters = openTelemetryOptions.CustomMeters.Append(TelemetryService.CasterMeterName);
            });
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            app.UsePathBase(_pathbase);

            app.UseCustomExceptionHandler();
            app.UseRouting();
            app.UseCors();

            app.UseAuthentication();
            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
                endpoints.MapHealthChecks($"/{_routePrefix}/health/ready", new HealthCheckOptions()
                {
                    Predicate = (check) => check.Tags.Contains("ready"),
                });

                endpoints.MapHealthChecks($"/{_routePrefix}/health/live", new HealthCheckOptions()
                {
                    Predicate = (check) => check.Tags.Contains("live"),
                });
                endpoints.MapHub<ProjectHub>("/hubs/project");
                endpoints.MapPrometheusScrapingEndpoint().RequireAuthorization();
            });

            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint($"{_pathbase}/swagger/v1/swagger.json", "Caster API V1");
                c.RoutePrefix = _routePrefix;
                c.OAuthClientId(_authOptions.ClientId);
                c.OAuthClientSecret(_authOptions.ClientSecret);
                c.OAuthAppName(_authOptions.ClientName);
                c.OAuthUsePkce();
            });
        }
    }
}
