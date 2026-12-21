// Copyright 2021 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Threading;
using Caster.Api.Infrastructure.HttpHandlers;
using Caster.Api.Infrastructure.Options;
using Caster.Api.Infrastructure.Swashbuckle.OperationFilters;
using Caster.Api.Infrastructure.Swashbuckle.ParameterFilters;
using Caster.Api.Infrastructure.Swashbuckle.SchemaFilters;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Extensions.Http;
using Player.Vm.Api;
using Caster.Api.Infrastructure.Swashbuckle.DocumentFilters;
using Microsoft.OpenApi;
using k8s;
using Caster.Api.Domain.Services.Terraform;
using Caster.Api.Domain.Services;
using Caster.Api.Domain.Services.Inventory;
using Microsoft.Extensions.Options;
using Caster.Api.Domain.Services.Modules;

namespace Caster.Api.Infrastructure.Extensions
{
    public static class ServiceCollectionExtensions
    {
        #region Api Clients

        public static void AddApiClients(this IServiceCollection services, ClientOptions clientOptions, TerraformOptions terraformOptions)
        {
            services.AddPlayerClient(clientOptions);
            services.AddIdentityClient(clientOptions);
            services.AddGitlabClient(clientOptions, terraformOptions);

            services.AddTransient<AuthenticatingHandler>();
        }

        private static IAsyncPolicy<HttpResponseMessage> GetPolicy(IServiceProvider serviceProvider, int maxRetryDelaySeconds, string serviceName)
        {
            var loggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>();

            return HttpPolicyExtensions
            .HandleTransientHttpError()
            .WaitAndRetryForeverAsync(
                sleepDurationProvider: retryAttempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, retryAttempt), maxRetryDelaySeconds)),
                onRetry: (exception, retryAttempt, calculatedWaitDuration) =>
                {
                    var logger = loggerFactory.CreateLogger<Policy>();
                    logger.LogError(exception.Exception, $"Attempt {retryAttempt}. Retrying connection to {serviceName}");
                });
        }

        private static void AddPlayerClient(this IServiceCollection services, ClientOptions clientOptions)
        {
            services.AddHttpClient("player", client =>
            {
                // Workaround to avoid TaskCanceledException after several retries. TODO: find a better way to handle this.
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .AddHttpMessageHandler<AuthenticatingHandler>()
            .AddPolicyHandler((sp, _) => GetPolicy(sp, clientOptions.MaxRetryDelaySeconds, "Player Vm Api"));

            services.AddScoped<IPlayerVmApiClient, PlayerVmApiClient>(p =>
            {
                var httpClientFactory = p.GetRequiredService<IHttpClientFactory>();
                var playerOptions = p.GetRequiredService<PlayerOptions>();

                var uri = new Uri(playerOptions.VmApiUrl);

                var httpClient = httpClientFactory.CreateClient("player");
                httpClient.BaseAddress = uri;

                var playerVmApiClient = new PlayerVmApiClient(httpClient, true)
                {
                    BaseUri = uri
                };

                return playerVmApiClient;
            });
        }

        private static void AddIdentityClient(this IServiceCollection services, ClientOptions clientOptions)
        {
            services.AddHttpClient("identity", client =>
            {
                // Workaround to avoid TaskCanceledException after several retries. TODO: find a better way to handle this.
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .AddPolicyHandler((sp, _) => GetPolicy(sp, clientOptions.MaxRetryDelaySeconds, "Identity"));
        }

        private static void AddGitlabClient(this IServiceCollection services, ClientOptions clientOptions, TerraformOptions terraformOptions)
        {
            services.AddHttpClient("gitlab", (sp, client) =>
            {
                // Workaround to avoid TaskCanceledException after several retries. TODO: find a better way to handle this.
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.BaseAddress = new Uri(terraformOptions.GitlabApiUrl);

                // A header rather than the private_token query parameter keeps the
                // token out of request urls, which proxies and access logs record.
                // Read per client so a reloaded token is picked up.
                var token = sp.GetRequiredService<IOptionsMonitor<TerraformOptions>>().CurrentValue.GitlabToken;

                if (!string.IsNullOrEmpty(token))
                {
                    client.DefaultRequestHeaders.Add("PRIVATE-TOKEN", token);
                }
            }).AddPolicyHandler((sp, _) => GetPolicy(sp, clientOptions.MaxRetryDelaySeconds, "Gitlab Api"));
        }


        #endregion

        #region Swagger

        public static void AddSwagger(this IServiceCollection services, AuthorizationOptions authOptions)
        {
            // XML Comments path
            var baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            var commentsFileName = Assembly.GetExecutingAssembly().GetName().Name + ".xml";
            var commentsFilePath = Path.Combine(baseDirectory, commentsFileName);

            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "Caster API", Version = "v1.1.0" });
                c.CustomSchemaIds(schemaIdStrategy);
                c.OperationFilter<JsonIgnoreQueryOperationFilter>();
                c.OperationFilter<DefaultResponseOperationFilter>();
                c.SchemaFilter<AutoRestEnumSchemaFilter>();
                c.ParameterFilter<AutoRestEnumParameterFilter>();
                c.DocumentFilter<ValidationProblemDetailsDocumentFilter>();

                c.AddSecurityDefinition("oauth2", new OpenApiSecurityScheme
                {
                    In = ParameterLocation.Header,
                    Type = SecuritySchemeType.OAuth2,
                    Flows = new OpenApiOAuthFlows
                    {
                        AuthorizationCode = new OpenApiOAuthFlow
                        {
                            AuthorizationUrl = new Uri(authOptions.AuthorizationUrl),
                            TokenUrl = new Uri(authOptions.TokenUrl),
                            Scopes = new Dictionary<string, string>()
                            {
                                {authOptions.AuthorizationScope, "public api access"}
                            }
                        }
                    }
                });

                c.AddSecurityRequirement((document) => new OpenApiSecurityRequirement
                {
                    { new OpenApiSecuritySchemeReference("oauth2", document), [authOptions.AuthorizationScope] }
                });

                c.EnableAnnotations();

                c.IncludeXmlComments(commentsFilePath);
                c.MapType<Optional<Guid?>>(() => new OpenApiSchema
                {
                    OneOf = new List<IOpenApiSchema>
                    {
                        new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" },
                        new OpenApiSchema { Type = JsonSchemaType.Null }
                    }
                });
                c.MapType<Optional<int?>>(() => new OpenApiSchema
                {
                    OneOf = new List<IOpenApiSchema>
                    {
                        new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
                        new OpenApiSchema { Type = JsonSchemaType.Null }
                    }
                });
                c.MapType<JsonElement?>(() => new OpenApiSchema
                {
                    OneOf = new List<IOpenApiSchema>
                    {
                        new OpenApiSchema { Type = JsonSchemaType.Object },
                        new OpenApiSchema { Type = JsonSchemaType.Null }
                    }
                });
            });
        }

        private static string schemaIdStrategy(Type currentClass)
        {
            var dataContractAttribute = currentClass.GetCustomAttribute<DataContractAttribute>();
            return dataContractAttribute != null && dataContractAttribute.Name != null ? dataContractAttribute.Name : currentClass.Name;
        }

        #endregion

        /// <summary>
        /// Registers the read-only infrastructure inventory readers. Safe to call
        /// when the feature is disabled or unconfigured - nothing connects until
        /// the background service runs and finds a connection with Inventory:Enabled.
        /// <para>
        /// Every provider is registered as an <see cref="IInventoryProvider"/>
        /// with its own named http client, and the only
        /// <see cref="IInventoryProviderClient"/> in the container is the
        /// dispatcher that picks between them. So nothing but configuration
        /// decides which provider runs, and an unconfigured provider costs
        /// nothing but a registration.
        /// </para>
        /// </summary>
        public static void AddInventoryServices(this IServiceCollection services)
        {
            services.AddInventoryHttpClient(VsphereInventoryClient.HttpClientName);

            services.AddInventoryHttpClient(ProxmoxInventoryClient.HttpClientName, handler =>
            {
                // The ticket auth path sets the PVEAuthCookie header itself, which
                // the handler's own cookie container would otherwise fight over.
                handler.UseCookies = false;
            });

            services.AddSingleton<IVimInventorySource, VimInventorySource>();
            services.AddSingleton<IInventoryProvider, VsphereInventoryClient>();
            services.AddSingleton<IInventoryProvider, ProxmoxInventoryClient>();

            services.AddSingleton<IInventoryProviderClient, InventoryProviderDispatcher>();
        }

        /// <summary>
        /// Two named http clients per inventory provider, so each provider gets its
        /// own timeout and handler, and each connection's InsecureSkipVerify picks
        /// between them on every read. See <see cref="InventoryHttpClients"/>.
        /// </summary>
        private static void AddInventoryHttpClient(
            this IServiceCollection services,
            string name,
            Action<HttpClientHandler> configureHandler = null)
        {
            foreach (var insecure in new[] { false, true })
            {
                services.AddHttpClient(insecure ? name + InventoryHttpClients.InsecureSuffix : name, client =>
                {
                    client.Timeout = TimeSpan.FromSeconds(60);
                })
                .ConfigurePrimaryHttpMessageHandler(() =>
                {
                    var handler = new HttpClientHandler();

                    if (insecure)
                    {
                        handler.ServerCertificateCustomValidationCallback =
                            HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
                    }

                    configureHandler?.Invoke(handler);

                    return handler;
                });
            }
        }

        public static void AddTerraformServices(this IServiceCollection services, TerraformOptions terraformOptions)
        {
            if (terraformOptions.KubernetesJobs.Enabled)
            {
                // Refuse to start rather than run jobs that would see every workspace's files.
                var volumeErrors = KubernetesJobVolumes.Validate(terraformOptions.KubernetesJobs, terraformOptions.PluginDirectory);
                if (volumeErrors.Count > 0)
                {
                    throw new InvalidOperationException(
                        "The Kubernetes job volume settings are invalid: " + string.Join(" ", volumeErrors));
                }

                services.AddScoped<ITerraformService, KubernetesTerraformService>();
                KubernetesClientConfiguration config;

                if (KubernetesClientConfiguration.IsInCluster())
                {
                    config = KubernetesClientConfiguration.InClusterConfig();
                }
                else
                {
                    config = KubernetesClientConfiguration.BuildConfigFromConfigFile(currentContext: string.IsNullOrEmpty(terraformOptions.KubernetesJobs.Context) ? null : terraformOptions.KubernetesJobs.Context);
                }

                var k8sClient = new Kubernetes(config);
                services.AddSingleton<IKubernetes>(k8sClient);
            }
            else
            {
                services.AddScoped<ITerraformService, ProcessTerraformService>();
            }
        }

        /// <summary>
        /// Registers the Module discovery seam. Safe to call when nothing is
        /// configured - no source is contacted until a Modules request runs and
        /// finds a configured source.
        /// <para>
        /// Every reader is registered as an <see cref="IModuleRepositoryProvider"/>,
        /// and the only <see cref="IModuleRepositoryService"/> in the container
        /// is the dispatcher that picks between them. So configuration alone
        /// decides which sources are read, and the legacy Gitlab path keeps
        /// working through the same seam with no config change.
        /// </para>
        /// </summary>
        public static void AddModuleRepositoryServices(this IServiceCollection services)
        {
            services.AddSingleton<IGitCommandRunner, GitCommandRunner>();
            services.AddSingleton<ModuleSourceStatusStore>();
            services.AddSingleton<ModuleSourceReadCache>();
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
                .TryAddSingleton(services, TimeProvider.System);
            services.AddSingleton<ModuleSourceFailureLog>();

            services.AddScoped<IModuleRepositoryProvider, GitlabModuleRepositoryProvider>();
            services.AddScoped<IModuleRepositoryProvider, GitModuleRepositoryProvider>();

            services.AddScoped<IModuleRepositoryService, ModuleRepositoryDispatcher>();
        }
    }
}
