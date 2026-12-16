using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Modules.Identity;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Generations;
using Mazda.Domain.Modules.Workspaces;
using Mazda.Domain.Modules.Mcp;
using Mazda.Domain.Modules.Recordings;
using Mazda.Domain.Modules.Tracing;
using Mazda.Domain.Modules.AutoLearn;
using Mazda.Domain.Modules.Validation;

namespace Mazda.Infrastructure.Persistence;

internal class ValidationRunConfig : IEntityTypeConfiguration<ValidationRun>
{
    public void Configure(EntityTypeBuilder<ValidationRun> b)
    {
        b.ToTable("validation_runs");
        b.HasKey(x => x.Id);
        // Client-generated id: an added run must be inserted, never updated.
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.OwnerId).HasColumnName("owner_id");
        b.Property(x => x.SignatureId).HasColumnName("signature_id");
        b.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.StartUrl).HasColumnName("start_url").HasMaxLength(ValidationRun.MaxUrl);
        b.Property(x => x.AllowedOriginsJson).HasColumnName("allowed_origins");
        b.Property(x => x.Hint).HasColumnName("hint");
        b.Property(x => x.RiskAcceptedAt).HasColumnName("risk_accepted_at");
        b.Property(x => x.CostUsd).HasColumnName("cost_usd").HasPrecision(18, 8);
        b.Property(x => x.Error).HasColumnName("error");
        b.Property(x => x.StartedAt).HasColumnName("started_at");
        b.Property(x => x.FinishedAt).HasColumnName("finished_at");
        b.Ignore(x => x.IsLive);
        b.HasOne<Signature>().WithMany().HasForeignKey(x => x.SignatureId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.SignatureId, x.CreatedAt });
        b.HasIndex(x => new { x.OwnerId, x.Status });
    }
}

/// <summary>Function results have no navigation from their run: they are read and written through the repository.</summary>
internal class FunctionValidationConfig : IEntityTypeConfiguration<FunctionValidation>
{
    public void Configure(EntityTypeBuilder<FunctionValidation> b)
    {
        b.ToTable("validation_functions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.RunId).HasColumnName("run_id");
        b.Property(x => x.FunctionId).HasColumnName("function_id");
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(120);
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(10);
        b.Property(x => x.Ordinal).HasColumnName("ordinal");
        b.Property(x => x.Verdict).HasColumnName("verdict").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.Summary).HasColumnName("summary");
        b.Property(x => x.Problem).HasColumnName("problem");
        b.Property(x => x.Runs).HasColumnName("runs");
        b.Property(x => x.PassingRuns).HasColumnName("passing_runs");
        b.Property(x => x.BodyBefore).HasColumnName("body_before");
        b.Property(x => x.BodyAfter).HasColumnName("body_after");
        b.Property(x => x.Undone).HasColumnName("undone");
        b.Property(x => x.StartedAt).HasColumnName("started_at");
        b.Property(x => x.FinishedAt).HasColumnName("finished_at");
        b.Ignore(x => x.IsOpen);
        b.HasOne<ValidationRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.RunId, x.Ordinal });
    }
}

internal class AutoLearnRunConfig : IEntityTypeConfiguration<AutoLearnRun>
{
    public void Configure(EntityTypeBuilder<AutoLearnRun> b)
    {
        b.ToTable("autolearn_runs");
        b.HasKey(x => x.Id);
        // Client-generated id: an added run must be inserted, never updated.
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.OwnerId).HasColumnName("owner_id");
        b.Property(x => x.SignatureId).HasColumnName("signature_id");
        b.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.StopReason).HasColumnName("stop_reason").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.StartUrl).HasColumnName("start_url").HasMaxLength(AutoLearnRun.MaxUrl);
        b.Property(x => x.AllowedOriginsJson).HasColumnName("allowed_origins");
        b.Property(x => x.Focus).HasColumnName("focus");
        b.Property(x => x.BudgetMinutes).HasColumnName("budget_minutes");
        b.Property(x => x.RiskAcceptedAt).HasColumnName("risk_accepted_at");
        b.Property(x => x.CostUsd).HasColumnName("cost_usd").HasPrecision(18, 8);
        b.Property(x => x.Error).HasColumnName("error");
        b.Property(x => x.StartedAt).HasColumnName("started_at");
        b.Property(x => x.ExploredAt).HasColumnName("explored_at");
        b.Property(x => x.FinishedAt).HasColumnName("finished_at");
        b.Ignore(x => x.IsLive);
        b.Ignore(x => x.Deadline);
        b.HasOne<Signature>().WithMany().HasForeignKey(x => x.SignatureId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.SignatureId, x.CreatedAt });
        b.HasIndex(x => new { x.OwnerId, x.Status });
    }
}

/// <summary>Sections have no navigation from their run: they are read and written through the repository.</summary>
internal class AutoLearnSectionConfig : IEntityTypeConfiguration<AutoLearnSection>
{
    public void Configure(EntityTypeBuilder<AutoLearnSection> b)
    {
        b.ToTable("autolearn_sections");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.RunId).HasColumnName("run_id");
        b.Property(x => x.Ordinal).HasColumnName("ordinal");
        b.Property(x => x.Area).HasColumnName("area").HasMaxLength(AutoLearnSection.MaxArea);
        b.Property(x => x.Intent).HasColumnName("intent").HasMaxLength(AutoLearnSection.MaxIntent);
        b.Property(x => x.Part).HasColumnName("part");
        b.Property(x => x.Outcome).HasColumnName("outcome").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.Summary).HasColumnName("summary");
        b.Property(x => x.Learned).HasColumnName("learned");
        b.Property(x => x.Note).HasColumnName("note");
        b.Property(x => x.RecordingId).HasColumnName("recording_id");
        b.Property(x => x.ActionCount).HasColumnName("action_count");
        b.Property(x => x.Analysis).HasColumnName("analysis").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.AnalysisError).HasColumnName("analysis_error");
        b.Property(x => x.StartedAt).HasColumnName("started_at");
        b.Property(x => x.FinishedAt).HasColumnName("finished_at");
        b.Ignore(x => x.IsOpen);
        b.Ignore(x => x.RecordingIntent);
        b.HasOne<AutoLearnRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.RunId, x.Ordinal });
    }
}

internal class FunctionBodyRevisionConfig : IEntityTypeConfiguration<FunctionBodyRevision>
{
    public void Configure(EntityTypeBuilder<FunctionBodyRevision> b)
    {
        b.ToTable("function_body_history");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.FunctionId).HasColumnName("function_id");
        b.Property(x => x.SignatureId).HasColumnName("signature_id");
        b.Property(x => x.SessionId).HasColumnName("session_id");
        b.Property(x => x.Body).HasColumnName("body");
        b.Property(x => x.Reason).HasColumnName("reason");
        b.HasIndex(x => new { x.FunctionId, x.CreatedAt });
    }
}

internal class RunTraceConfig : IEntityTypeConfiguration<RunTrace>
{
    public void Configure(EntityTypeBuilder<RunTrace> b)
    {
        b.ToTable("run_traces");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.OwnerId).HasColumnName("owner_id");
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(30);
        b.Property(x => x.SubjectId).HasColumnName("subject_id");
        b.Property(x => x.Label).HasColumnName("label");
        b.Property(x => x.TotalMs).HasColumnName("total_ms");
        b.Property(x => x.TraceJson).HasColumnName("trace_json");
        b.HasIndex(x => new { x.SubjectId, x.CreatedAt });
    }
}

public class MazdaDbContext(DbContextOptions<MazdaDbContext> options) : DbContext(options), IUnitOfWork
{
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSettings> UserSettings => Set<UserSettings>();
    public DbSet<Mazda.Domain.Modules.Settings.LlmSettings> LlmSettings => Set<Mazda.Domain.Modules.Settings.LlmSettings>();
    public DbSet<Signature> Signatures => Set<Signature>();
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<SignatureElement> SignatureElements => Set<SignatureElement>();
    public DbSet<SignatureDependency> SignatureDependencies => Set<SignatureDependency>();
    public DbSet<SignatureFunction> SignatureFunctions => Set<SignatureFunction>();
    public DbSet<Generation> Generations => Set<Generation>();
    public DbSet<McpTool> McpTools => Set<McpTool>();
    public DbSet<RecordingSession> RecordingSessions => Set<RecordingSession>();
    public DbSet<RecordingEvent> RecordingEvents => Set<RecordingEvent>();
    public DbSet<FunctionBodyRevision> FunctionBodyRevisions => Set<FunctionBodyRevision>();
    public DbSet<RunTrace> RunTraces => Set<RunTrace>();
    public DbSet<AutoLearnRun> AutoLearnRuns => Set<AutoLearnRun>();
    public DbSet<AutoLearnSection> AutoLearnSections => Set<AutoLearnSection>();
    public DbSet<ValidationRun> ValidationRuns => Set<ValidationRun>();
    public DbSet<FunctionValidation> FunctionValidations => Set<FunctionValidation>();
    public DbSet<Mazda.Domain.Modules.Usage.LlmCall> LlmCalls => Set<Mazda.Domain.Modules.Usage.LlmCall>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.ApplyConfiguration(new FunctionBodyRevisionConfig());
        mb.ApplyConfiguration(new RunTraceConfig());
        mb.ApplyConfiguration(new AutoLearnRunConfig());
        mb.ApplyConfiguration(new AutoLearnSectionConfig());
        mb.ApplyConfiguration(new ValidationRunConfig());
        mb.ApplyConfiguration(new FunctionValidationConfig());
        mb.ApplyConfiguration(new UserConfig());
        mb.ApplyConfiguration(new UserSettingsConfig());
        mb.ApplyConfiguration(new LlmSettingsConfig());
        mb.ApplyConfiguration(new LlmCallConfig());
        mb.ApplyConfiguration(new WorkspaceConfig());
        mb.ApplyConfiguration(new SignatureConfig());
        mb.ApplyConfiguration(new SignatureElementConfig());
        mb.ApplyConfiguration(new SignatureDependencyConfig());
        mb.ApplyConfiguration(new SignatureFunctionConfig());
        mb.ApplyConfiguration(new GenerationConfig());
        mb.ApplyConfiguration(new McpToolConfig());
        mb.ApplyConfiguration(new RecordingSessionConfig());
        mb.ApplyConfiguration(new RecordingEventConfig());
    }

    Task<int> IUnitOfWork.SaveChangesAsync(CancellationToken ct) => base.SaveChangesAsync(ct);

    async Task<T> IUnitOfWork.InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        if (Database.CurrentTransaction is not null) return await work(ct);
        await using var tx = await Database.BeginTransactionAsync(ct);
        var result = await work(ct);
        await tx.CommitAsync(ct);
        return result;
    }
}

internal class LlmSettingsConfig : IEntityTypeConfiguration<Mazda.Domain.Modules.Settings.LlmSettings>
{
    public void Configure(EntityTypeBuilder<Mazda.Domain.Modules.Settings.LlmSettings> b)
    {
        b.ToTable("llm_settings");
        b.HasKey(x => x.Id);
        b.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(30);
        b.Property(x => x.OpenAiBaseUrl).HasColumnName("openai_base_url").HasMaxLength(2000);
        b.Property(x => x.OpenAiApiKey).HasColumnName("openai_api_key").HasMaxLength(2000);
        b.Property(x => x.OpenAiAnalyzerModel).HasColumnName("openai_analyzer_model").HasMaxLength(200);
        b.Property(x => x.OpenAiGeneratorModel).HasColumnName("openai_generator_model").HasMaxLength(200);
        b.Property(x => x.ClaudeBridgeUrl).HasColumnName("claude_bridge_url").HasMaxLength(2000);
        b.Property(x => x.ClaudeAnalyzerModel).HasColumnName("claude_analyzer_model").HasMaxLength(200);
        b.Property(x => x.ClaudeGeneratorModel).HasColumnName("claude_generator_model").HasMaxLength(200);
        b.Property(x => x.ClaudeAgentModel).HasColumnName("claude_agent_model").HasMaxLength(200);
        b.Property(x => x.ClaudeAgentEffort).HasColumnName("claude_agent_effort").HasMaxLength(20);
        b.Property(x => x.ClaudeAgentStopAtFiveHourPercent).HasColumnName("claude_agent_stop_at_five_hour_percent");
        b.Property(x => x.CodexAnalyzerModel).HasColumnName("codex_analyzer_model").HasMaxLength(200);
        b.Property(x => x.CodexGeneratorModel).HasColumnName("codex_generator_model").HasMaxLength(200);
        b.Property(x => x.CodexAgentModel).HasColumnName("codex_agent_model").HasMaxLength(200);
        b.Property(x => x.CodexAgentEffort).HasColumnName("codex_agent_effort").HasMaxLength(20);
        b.Property(x => x.CodexAgentStopAtFiveHourPercent).HasColumnName("codex_agent_stop_at_five_hour_percent");
        b.Property(x => x.TimeoutSeconds).HasColumnName("timeout_seconds");
        b.Property(x => x.PricesJson).HasColumnName("prices_json");
    }
}

internal class LlmCallConfig : IEntityTypeConfiguration<Mazda.Domain.Modules.Usage.LlmCall>
{
    public void Configure(EntityTypeBuilder<Mazda.Domain.Modules.Usage.LlmCall> b)
    {
        b.ToTable("llm_calls");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Ignore(x => x.TotalTokens);
        b.Property(x => x.OwnerId).HasColumnName("owner_id");
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(40);
        b.Property(x => x.SubjectId).HasColumnName("subject_id");
        b.Property(x => x.SubjectLabel).HasColumnName("subject_label").HasMaxLength(300);
        b.Property(x => x.Purpose).HasColumnName("purpose").HasMaxLength(100);
        b.Property(x => x.TraceId).HasColumnName("trace_id");
        b.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(30);
        b.Property(x => x.Model).HasColumnName("model").HasMaxLength(200);
        b.Property(x => x.ResolvedModel).HasColumnName("resolved_model").HasMaxLength(200);
        b.Property(x => x.InputTokens).HasColumnName("input_tokens");
        b.Property(x => x.CacheReadTokens).HasColumnName("cache_read_tokens");
        b.Property(x => x.CacheWriteTokens).HasColumnName("cache_write_tokens");
        b.Property(x => x.OutputTokens).HasColumnName("output_tokens");
        b.Property(x => x.ReasoningTokens).HasColumnName("reasoning_tokens");
        b.Property(x => x.CostUsd).HasColumnName("cost_usd").HasPrecision(18, 8);
        b.Property(x => x.CostSource).HasColumnName("cost_source").HasMaxLength(20);
        b.Property(x => x.PricesJson).HasColumnName("prices_json");
        b.Property(x => x.DurationMs).HasColumnName("duration_ms");
        b.Property(x => x.Ok).HasColumnName("ok");
        b.Property(x => x.Error).HasColumnName("error").HasMaxLength(2000);
        b.HasIndex(x => new { x.OwnerId, x.CreatedAt });
        b.HasIndex(x => x.SubjectId);
    }
}

internal class UserSettingsConfig : IEntityTypeConfiguration<UserSettings>
{
    public void Configure(EntityTypeBuilder<UserSettings> b)
    {
        b.ToTable("user_settings");
        b.HasKey(x => x.Id);
        b.Property(x => x.UserId).HasColumnName("user_id");
        // One settings row per user; the unique index is what makes
        // GetOrCreate safe against a double-create race.
        b.HasIndex(x => x.UserId).IsUnique();
        b.Property(x => x.CdpPort).HasColumnName("cdp_port");
        b.Property(x => x.AttachedTargetId).HasColumnName("attached_target_id").HasMaxLength(200);
        b.Property(x => x.AttachedTitle).HasColumnName("attached_title").HasMaxLength(500);
        b.Property(x => x.AttachedUrl).HasColumnName("attached_url").HasMaxLength(2000);
    }
}

internal class UserConfig : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> b)
    {
        b.ToTable("users");
        b.HasKey(x => x.Id);
        b.Property(x => x.Email).HasMaxLength(320).IsRequired();
        b.HasIndex(x => x.Email).IsUnique();
        b.Property(x => x.DisplayName).HasMaxLength(120).IsRequired();
        b.Property(x => x.PasswordHash).HasMaxLength(200).IsRequired();
    }
}

internal class SignatureConfig : IEntityTypeConfiguration<Signature>
{
    public void Configure(EntityTypeBuilder<Signature> b)
    {
        b.ToTable("signatures");
        b.HasKey(x => x.Id);
        b.Property(x => x.Name).HasMaxLength(120).IsRequired();
        b.Property(x => x.Version).HasMaxLength(20);
        b.Property(x => x.Source).HasMaxLength(500);
        b.Property(x => x.SourceCode).HasColumnName("source_code");
        b.Property(x => x.Type).HasMaxLength(40);
        b.Property(x => x.HumanDescription).HasColumnName("human_description").HasMaxLength(50_000);
        b.Property(x => x.UserFlowsJson).HasColumnName("user_flows").HasMaxLength(200_000);
        b.Property(x => x.RelationshipsJson).HasColumnName("relationships_json").HasMaxLength(500_000);
        b.Property(x => x.Mode).HasColumnName("mode").HasMaxLength(20);
        b.HasIndex(x => new { x.OwnerId, x.Name });
        // The workspace it sits in. Deleting a workspace moves its signatures
        // up first (application layer); SET NULL is the safety net.
        b.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
        b.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.SetNull);
        b.HasIndex(x => x.WorkspaceId);
        b.HasMany(x => x.Elements).WithOne()
         .HasForeignKey(e => e.SignatureId).OnDelete(DeleteBehavior.Cascade);
        b.Metadata.FindNavigation(nameof(Signature.Elements))!
         .SetPropertyAccessMode(PropertyAccessMode.Field);
        // Dependencies (signature → signatures it depends on). The cascade is
        // on the signature->dependency edge: if THIS signature is deleted, the
        // join rows go too. The reverse edge (dep target deleted) is handled
        // by a separate FK without a navigation; see SignatureDependencyConfig.
        b.HasMany(x => x.Dependencies).WithOne()
         .HasForeignKey(d => d.SignatureId).OnDelete(DeleteBehavior.Cascade);
        b.Metadata.FindNavigation(nameof(Signature.Dependencies))!
         .SetPropertyAccessMode(PropertyAccessMode.Field);
        // Function catalogue rows cascade with the signature — deleting a
        // signature must not leave orphan function bodies referencing dead
        // selectors, and repos never load functions independently.
        b.HasMany(x => x.Functions).WithOne()
         .HasForeignKey(f => f.SignatureId).OnDelete(DeleteBehavior.Cascade);
        b.Metadata.FindNavigation(nameof(Signature.Functions))!
         .SetPropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal class WorkspaceConfig : IEntityTypeConfiguration<Workspace>
{
    public void Configure(EntityTypeBuilder<Workspace> b)
    {
        b.ToTable("workspaces");
        b.HasKey(x => x.Id);
        b.Property(x => x.OwnerId).HasColumnName("owner_id").IsRequired();
        b.Property(x => x.ParentId).HasColumnName("parent_id");
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(Workspace.MaxNameLength).IsRequired();
        b.Property(x => x.Description).HasColumnName("description");
        b.HasOne<Workspace>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.SetNull);
        b.HasIndex(x => new { x.OwnerId, x.ParentId });
    }
}

internal class SignatureDependencyConfig : IEntityTypeConfiguration<SignatureDependency>
{
    public void Configure(EntityTypeBuilder<SignatureDependency> b)
    {
        b.ToTable("signature_dependencies");
        // Composite PK — a signature can appear once per (target) dependency.
        b.HasKey(x => new { x.SignatureId, x.DependsOnSignatureId });
        b.Property(x => x.SignatureId).HasColumnName("signature_id");
        b.Property(x => x.DependsOnSignatureId).HasColumnName("depends_on_signature_id");
        // FK to the TARGET signature, so when the dep target is deleted these
        // rows are cleaned up too. The dependency-OWNER side is configured on
        // SignatureConfig (HasMany Dependencies WithOne) — we leave THAT FK
        // implicit here (no .HasOne to Signatures on the owner side) so EF
        // doesn't double-register the relationship.
        b.HasOne<Signature>().WithMany()
         .HasForeignKey(d => d.DependsOnSignatureId)
         .OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => x.DependsOnSignatureId);
    }
}

internal class SignatureElementConfig : IEntityTypeConfiguration<SignatureElement>
{
    public void Configure(EntityTypeBuilder<SignatureElement> b)
    {
        b.ToTable("signature_elements");
        b.HasKey(x => x.Id);
        b.Property(x => x.ElementSelector).HasColumnName("element_selector").HasMaxLength(500).IsRequired();
        b.Property(x => x.Category).HasColumnName("category").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.ElementType).HasMaxLength(40).IsRequired();
        b.Property(x => x.ElementLogic).HasColumnName("element_logic");
        b.Property(x => x.ElementDescription).HasMaxLength(1000);
        // Provenance (Source / Recorded / Manual). Stored by name like Category.
        b.Property(x => x.Origin).HasColumnName("origin").HasConversion<string>().HasMaxLength(20);
        b.HasIndex(x => new { x.SignatureId, x.Order });
    }
}

internal class SignatureFunctionConfig : IEntityTypeConfiguration<SignatureFunction>
{
    public void Configure(EntityTypeBuilder<SignatureFunction> b)
    {
        b.ToTable("signature_functions");
        b.HasKey(x => x.Id);
        b.Property(x => x.SignatureId).HasColumnName("signature_id").IsRequired();
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(120).IsRequired();
        // Kind serialised as its enum name string ("State" / "Action") — same
        // pattern as SignatureElement.Category. Keeps DB values grep-friendly
        // and survives enum-value reordering.
        b.Property(x => x.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(20).IsRequired();
        // Description and preconditions are intentionally unbounded — the LLM
        // may produce a multi-sentence description, and preconditions can grow
        // as we surface more author-authored context to the planner.
        b.Property(x => x.Description).HasColumnName("description");
        b.Property(x => x.Preconditions).HasColumnName("preconditions");
        // Schemas are opaque JSON blobs; storing as `text` (via unbounded
        // string) matches how relationships_json and user_flows are stored.
        // Not jsonb — we only ever round-trip them verbatim, never query into
        // them from SQL.
        b.Property(x => x.ParametersJsonSchema).HasColumnName("parameters_schema");
        b.Property(x => x.ReturnsJsonSchema).HasColumnName("returns_schema");
        // Bodies can be dozens of lines; leave unbounded.
        b.Property(x => x.Body).HasColumnName("body");
        // `order` is a SQL reserved word so it gets quoted by EF's identifier
        // quoting when we override the column name; safe here because HasColumnName
        // routes through the same quoter.
        b.Property(x => x.Order).HasColumnName("order");
        // Uniqueness on (signature, name) — the planner LLM addresses functions
        // by name in the plan JSON, and duplicate names would silently make one
        // of them unreachable. Enforce at the DB so the constraint outlives any
        // application-layer validation drift.
        b.HasIndex(x => new { x.SignatureId, x.Name }).IsUnique();
        b.HasIndex(x => new { x.SignatureId, x.Order });
    }
}

internal class GenerationConfig : IEntityTypeConfiguration<Generation>
{
    public void Configure(EntityTypeBuilder<Generation> b)
    {
        b.ToTable("generations");
        b.HasKey(x => x.Id);
        b.Property(x => x.Source).HasColumnName("source").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.McpToolId).HasColumnName("mcp_tool_id");
        b.HasIndex(x => x.McpToolId);
        // A run targets a signature OR a workspace; ScopeJson is what a
        // workspace run used (see RunScope.ToStoredJson).
        b.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
        b.Property(x => x.ScopeJson).HasColumnName("scope_json");
        b.HasIndex(x => x.WorkspaceId);
        // Runtime artefacts under the function-catalogue architecture. The
        // legacy columns (setup_prompt / test_prompt / setup_script /
        // analyze_state_* / test_script / final_script) live on in the DB
        // for now, but are not mapped here — EF ignores them entirely.
        // Program.cs's migration drops NOT NULL on the two that were
        // required so INSERTs from the new mapping succeed with them
        // absent.
        b.Property(x => x.Prompt).HasColumnName("prompt");
        b.Property(x => x.GatheredStateJson).HasColumnName("gathered_state_json");
        b.Property(x => x.PlanJson).HasColumnName("plan_json");
        b.Property(x => x.ExecutionEnvelopeJson).HasColumnName("execution_envelope_json");
        b.Property(x => x.ForensicsJson).HasColumnName("forensics_json");
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.ExecutionStatus).HasColumnName("execution_status").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.ExecutionLog).HasColumnName("execution_log");
        b.Property(x => x.ExitCode).HasColumnName("exit_code");
        b.Property(x => x.ExecutionStartedAt).HasColumnName("execution_started_at");
        b.Property(x => x.ExecutionEndedAt).HasColumnName("execution_ended_at");
        b.HasIndex(x => new { x.OwnerId, x.CreatedAt });
    }
}

internal class McpToolConfig : IEntityTypeConfiguration<McpTool>
{
    public void Configure(EntityTypeBuilder<McpTool> b)
    {
        b.ToTable("mcp_tools");
        b.HasKey(x => x.Id);
        b.Property(x => x.OwnerId).HasColumnName("owner_id").IsRequired();
        // A tool runs a signature OR a workspace: exactly one of these is set.
        b.Property(x => x.SignatureId).HasColumnName("signature_id");
        b.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(80).IsRequired();
        b.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(120);
        b.Property(x => x.Description).HasColumnName("description");
        b.Property(x => x.DefaultPrompt).HasColumnName("default_prompt");
        b.Property(x => x.Enabled).HasColumnName("enabled");
        // Tool NAMES are how the calling LLM addresses a tool (`tools/call name=...`).
        // They must be unique per user. The DB index enforces it.
        b.HasIndex(x => new { x.OwnerId, x.Name }).IsUnique();
        b.HasIndex(x => x.SignatureId);
    }
}

internal class RecordingSessionConfig : IEntityTypeConfiguration<RecordingSession>
{
    public void Configure(EntityTypeBuilder<RecordingSession> b)
    {
        b.ToTable("recording_sessions");
        b.HasKey(x => x.Id);
        b.Property(x => x.OwnerId).HasColumnName("owner_id").IsRequired();
        b.Property(x => x.SignatureId).HasColumnName("signature_id").IsRequired();
        b.Property(x => x.Label).HasColumnName("label").HasMaxLength(200);
        b.Property(x => x.LabelIsAuto).HasColumnName("label_is_auto");
        b.Property(x => x.Intent).HasColumnName("intent");
        b.Property(x => x.Understanding).HasColumnName("understanding");
        b.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.StartedAt).HasColumnName("started_at");
        b.Property(x => x.EndedAt).HasColumnName("ended_at");
        b.Property(x => x.StartUrl).HasColumnName("start_url").HasMaxLength(2000);
        b.Property(x => x.AllowedOriginsJson).HasColumnName("allowed_origins");
        b.Property(x => x.CaptureBodies).HasColumnName("capture_bodies");
        b.Property(x => x.MaskAllInputs).HasColumnName("mask_all_inputs");
        b.Property(x => x.CdpPort).HasColumnName("cdp_port");
        b.Property(x => x.TargetId).HasColumnName("target_id").HasMaxLength(200);
        b.Property(x => x.EventCount).HasColumnName("event_count");
        b.Property(x => x.ActionCount).HasColumnName("action_count");
        b.Property(x => x.Truncated).HasColumnName("truncated");
        b.Property(x => x.Error).HasColumnName("error");
        // Opaque JSON blobs, round-tripped verbatim — text, not jsonb.
        b.Property(x => x.EpisodesJson).HasColumnName("episodes_json");
        b.Property(x => x.ProposalJson).HasColumnName("proposal_json");
        b.Property(x => x.AppliedAt).HasColumnName("applied_at");
        b.Property(x => x.UseForGrounding).HasColumnName("use_for_grounding");
        b.Property(x => x.AutoLearnSectionId).HasColumnName("autolearn_section_id");
        b.Property(x => x.LearnError).HasColumnName("learn_error");
        b.Ignore(x => x.IsActive);
        // Deleting the signature deletes its recordings (and, via the events
        // FK, their raw events).
        b.HasOne<Signature>().WithMany()
         .HasForeignKey(x => x.SignatureId)
         .OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.SignatureId, x.CreatedAt });
        b.HasIndex(x => new { x.OwnerId, x.Status });
    }
}

internal class RecordingEventConfig : IEntityTypeConfiguration<RecordingEvent>
{
    public void Configure(EntityTypeBuilder<RecordingEvent> b)
    {
        b.ToTable("recording_events");
        b.HasKey(x => x.Id);
        b.Property(x => x.SessionId).HasColumnName("session_id").IsRequired();
        b.Property(x => x.Seq).HasColumnName("seq");
        b.Property(x => x.TMs).HasColumnName("t_ms");
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(20).IsRequired();
        b.Property(x => x.ActionId).HasColumnName("action_id").HasMaxLength(64);
        b.Property(x => x.PayloadJson).HasColumnName("payload_json");
        b.HasOne<RecordingSession>().WithMany()
         .HasForeignKey(x => x.SessionId)
         .OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.SessionId, x.Seq });
    }
}
