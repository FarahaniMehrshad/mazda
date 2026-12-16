using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Services;

namespace Mazda.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        var asm = Assembly.GetExecutingAssembly();
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(asm));
        services.AddValidatorsFromAssembly(asm);
        // Attributes every LLM call a request causes to the signed-in user.
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(Mazda.Application.Common.Usage.LlmUsageScopeBehavior<,>));
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
        // Effective-signature resolver — loads root + transitive deps, BFS
        // by level, used by generation use cases to merge dep elements into
        // the LLM context.
        services.AddScoped<IEffectiveSignatureResolver, EffectiveSignatureResolver>();
        services.AddScoped<Mazda.Application.Modules.Workspaces.WorkspaceScopeResolver>();
        services.AddScoped<Mazda.Application.Modules.Workspaces.WorkspaceNeighbours>();
        services.AddScoped<Mazda.Application.Modules.Workspaces.RunScopeLoader>();
        services.AddScoped<Mazda.Application.Modules.Mcp.McpTargets>();
        // "Learn automatically": the runs live in this process, and the MCP tools the agent drives the tab with.
        services.AddSingleton<Mazda.Application.Modules.AutoLearn.AutoLearnLive>();
        services.AddSingleton<Mazda.Application.Common.Usage.SubscriptionUsageMonitor>();
        // The LLM calls waiting for an answer, so pages can show that Mazda is working.
        services.AddSingleton<Mazda.Application.Common.Usage.LlmActivity>();
        // Plans and runs the author can stop from the Run page.
        services.AddSingleton<Mazda.Application.Modules.Generations.RunStops>();
        services.AddSingleton<Mazda.Application.Modules.AutoLearn.AutoLearnToolbox>();
        services.AddSingleton<Mazda.Application.Modules.Validation.ValidationLive>();
        services.AddSingleton<Mazda.Application.Modules.Validation.ValidationToolbox>();
        // AutoPilot: learning from each recording by itself, in the background.
        services.AddSingleton<Mazda.Application.Modules.Recordings.AutoPilotLearning>();
        services.AddSingleton<Mazda.Application.Modules.Signatures.CatalogueBuilds>();
        return services;
    }
}

public class ValidationBehavior<TRequest, TResponse>(IEnumerable<IValidator<TRequest>> validators)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
    {
        if (!validators.Any()) return await next();
        var ctx = new ValidationContext<TRequest>(request);
        var failures = (await Task.WhenAll(validators.Select(v => v.ValidateAsync(ctx, ct))))
            .SelectMany(r => r.Errors).Where(f => f is not null).ToList();
        if (failures.Count > 0) throw new ValidationException(failures);
        return await next();
    }
}
