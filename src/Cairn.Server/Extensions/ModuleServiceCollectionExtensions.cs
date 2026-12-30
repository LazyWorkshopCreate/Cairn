using Cairn.Server.Identity;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Analytics;
using Cairn.Server.Archiving;
using Cairn.Server.Audit;
using Cairn.Server.Diagnostics;
using Cairn.Server.Discussions;
using Cairn.Server.Files;
using Cairn.Server.Indexing;
using Cairn.Server.Projects;
using Cairn.Server.Releases;
using Cairn.Server.Sites;
using Cairn.Server.Tasks;
using Cairn.Server.Workspaces;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cairn.Server.Extensions;

internal static class ModuleServiceCollectionExtensions
{
    internal static void AddCairnModules(this IServiceCollection services, IConfiguration config)
    {
        services.AddControllers(options => options.Filters.Add<TrackingExceptionFilter>());
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<Cairn.Server.Hosting.WriteFreeze>();
        services.AddSingleton<LocalIndexWakeupBus>();
        services.AddSingleton<DeepSeekRateGate>();
        services.AddSingleton<ISearchTokenizer>(CjkBigramSearchTokenizer.Default);
        services.AddScoped<SearchDocumentWriter>();
        services.AddScoped<UnifiedSearchService>();
        services.AddMemoryCache();
        services.AddHttpClient("DeepSeek", client =>
        {
            client.BaseAddress = new Uri("https://api.deepseek.com/");
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false
        }).RemoveAllLoggers();
        services.AddScoped<DeepSeekSummaryClient>();
        services.AddSingleton<ModelCallAttemptRecorder>();
        services.AddOptions<DiagnosticsOptions>().Bind(config.GetSection(DiagnosticsOptions.Section));
        services.AddSingleton<DiagnosticFileWriter>();
        services.AddSingleton<DiagnosticLogService>();
        services.AddOptions<ArchiveOptions>().Bind(config.GetSection(ArchiveOptions.Section));
        services.AddScoped<LogArchiveService>();
        services.AddSingleton<AuditJournal>();
        services.AddScoped<PersonalWorkspaceService>();
        services.AddScoped<WorkspaceAccessService>();
        services.AddScoped<ResourceAgentInstructionService>();
        services.AddScoped<AgentRuleTemplateSeeder>();
        services.AddScoped<AgentRuleTemplateService>();
        services.AddScoped<ProjectAccessService>();
        services.AddScoped<ProjectService>();
        services.AddScoped<RequirementQueryService>();
        services.AddScoped<RequirementCommandService>();
        services.AddScoped<TaskQueryService>();
        services.AddScoped<UserPreferenceService>();
        services.AddSingleton<ShanghaiBusinessClock>();
        services.AddScoped<TaskCommandService>();
        services.AddScoped<TaskReferenceResolver>();
        services.AddScoped<TaskAttachmentService>();
        services.AddScoped<ProjectWorkflowResolver>();
        services.AddScoped<ProjectWorkflowService>();
        services.AddScoped<ReleaseCommandService>();
        services.AddScoped<ReleaseQueryService>();
        services.AddScoped<AnalyticsScopeService>();
        services.AddScoped<AnalyticsFactsService>();
        services.AddScoped<AnalyticsDefinitionService>();
        services.AddScoped<ProjectAnalyticsCommandService>();
        services.AddScoped<ProjectAnalyticsQueryService>();
        services.AddSingleton<AnalyticsExecutionGuard>();
        services.AddSingleton<AnalyticsRunContext>();
        services.AddSingleton<TaskCursor>();
        services.AddOptions<DiscussionOptions>().Bind(config.GetSection(DiscussionOptions.Section));
        services.AddScoped<NormalizedTextService>();
        services.AddScoped<SiteAccessService>();
        services.AddSingleton<SiteWriteCheckpoint>();
        services.AddSingleton<SiteHostPolicy>();
        services.AddSingleton<ViewerHostPolicy>();
        services.AddScoped<SiteBrowserAccess>();
        services.AddScoped<SitePublicLinkAccess>();
        services.AddScoped<FileTreeService>();
        services.AddScoped<FileLinkAuditService>();
        services.AddScoped<FileRevisionWriter>();
        services.AddScoped<HtmlPreviewPolicyEvaluator>();
        services.AddOptions<DiffOptions>().Bind(config.GetSection(DiffOptions.Section));
        services.AddScoped<FileDiffService>();
        services.AddSingleton<IImmutableBlobStore, LocalBlobStore>();
        services.AddSingleton<UploadStagingBudget>();
        services.AddOptions<SiteUploadOptions>().Bind(config.GetSection(SiteUploadOptions.Section));
        services.AddSingleton<SiteUploadBudget>();
        services.AddSingleton<IStagingDiskSpaceProbe, DriveStagingDiskSpaceProbe>();
        services.AddHostedService<FileLexicalIndexWorker>();
        services.AddHostedService<SiteLexicalIndexWorker>();
        services.AddHostedService<FileEnrichmentWorker>();
        services.AddHostedService<SiteEnrichmentWorker>();
        services.AddHostedService<SearchDocumentBackfillWorker>();
        services.AddHostedService<TaskAttachmentCleanupWorker>();
        services.AddHostedService<HtmlPreviewTicketCleanupWorker>();
        services.AddHostedService<LogArchiveAndRotationWorker>();
        services.AddHostedService<AuditReplayWorker>();
    }
}
