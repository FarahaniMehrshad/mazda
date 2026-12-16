using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Mazda.Api.Auth;
using Mazda.Api.Endpoints;
using Mazda.Api.Mcp;
using Mazda.Api.Middleware;
using Mazda.Application;
using Mazda.Application.Common.Abstractions;
using Mazda.Infrastructure;
using Mazda.Infrastructure.Persistence;
using Mazda.Infrastructure.Security;

var builder = WebApplication.CreateBuilder(args);

// ── Layers ────────────────────────────────────────────────────────
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

// ── HTTP plumbing ─────────────────────────────────────────────────
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();
// Per-process registry of open MCP legacy-SSE sessions (one channel per
// active SSE stream). Singleton so POSTs on /mcp/messages can find the same
// session that the GET handler is draining.
builder.Services.AddSingleton<Mazda.Api.Mcp.McpServer.SseSessionRegistry>();
builder.Services.AddExceptionHandler<ValidationExceptionHandler>();
// Catch-all handler runs AFTER the validation one. Logs the real exception and,
// in Development, includes the message/stack in the response body so 500s aren't
// blind. Without this, the default ProblemDetails handler returns the bare
// {status:500} shape the user reported.
builder.Services.AddExceptionHandler<DevExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

// ── Auth ─────────────────────────────────────────────────────────
var jwt = builder.Configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opts =>
    {
        opts.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Secret)),
            ClockSkew = TimeSpan.FromMinutes(1)
        };
    });
builder.Services.AddAuthorization();

// ── CORS for the Vite dev server ──────────────────────────────────
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(
        builder.Configuration["Cors:AllowedOrigin"] ?? "http://localhost:5173")
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));

// ── OpenAPI ──────────────────────────────────────────────────────
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

// ── Create schema on boot in dev (no migrations defined yet) ─────
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<MazdaDbContext>();
    db.Database.EnsureCreated();

    // EnsureCreated() does nothing on an existing DB, so columns added
    // after the table was first materialized never appear. Patch them in
    // idempotently. Postgres ADD COLUMN IF NOT EXISTS is safe to re-run.
    //
    // The blocks that used to add and widen the pre-catalogue script/prompt
    // columns are gone — those columns are dropped at the end of this
    // startup sequence, so adding them here first would churn the table on
    // every boot.

    // Category discriminator on signature_elements (Interactive vs Informational).
    // Existing rows back-fill to Interactive — that's what they all were before
    // this feature existed, so the default keeps prior signatures behaving the
    // same. Subsequent analyzer runs can also include Informational rows.
    // element_logic: free-form structural / lifecycle / relational notes —
    // empty by default; populated by the analyzer when worth describing.
    db.Database.ExecuteSqlRaw("""
        ALTER TABLE signature_elements
            ADD COLUMN IF NOT EXISTS category      varchar(20) NOT NULL DEFAULT 'Interactive',
            ADD COLUMN IF NOT EXISTS element_logic text        NOT NULL DEFAULT '';
        """);

    // The actual bundled component source (separate from `source` which is the
    // short label like "Component.tsx" / "manage-data-structure/ (33 files)").
    // Re-analyze steps need this to call the LLM again without a fresh upload.
    db.Database.ExecuteSqlRaw("""
        ALTER TABLE signatures
            ADD COLUMN IF NOT EXISTS source_code text NOT NULL DEFAULT '';
        """);

    // AutoPilot or Manual (see SignatureModes). Every signature made before the
    // modes existed was built the manual way, so they stay Manual.
    db.Database.ExecuteSqlRaw("""
        ALTER TABLE signatures
            ADD COLUMN IF NOT EXISTS mode varchar(20) NOT NULL DEFAULT 'Manual';
        """);

    // MCP server: per-user tool registry + provenance fields on the existing
    // generations table so MCP-driven runs are visible alongside wizard runs.
    //
    // Casing matters here: EF Core quotes identifiers, and Postgres is
    // case-sensitive when quoted. Inherited properties on Entity (Id,
    // CreatedAt, UpdatedAt) are NOT explicitly mapped anywhere in this
    // codebase, so EF emits them as "Id"/"CreatedAt"/"UpdatedAt" (PascalCase).
    // Everything we DO explicitly map via HasColumnName(...) uses snake_case.
    // The CREATE TABLE below mirrors that mixed convention exactly — otherwise
    // INSERT will fail with "column \"Id\" of relation \"mcp_tools\" does not
    // exist" and the endpoint 500s.
    db.Database.ExecuteSqlRaw("""
        -- Self-heal anyone who hit the buggy first cut of this migration where
        -- id/created_at/updated_at were snake_case (EF expects "Id"/"CreatedAt"
        -- /"UpdatedAt" with the casing preserved via quotes). Safe to run on a
        -- table that doesn't exist or already has the right shape.
        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM information_schema.columns
                       WHERE table_name='mcp_tools' AND column_name='id') THEN
                ALTER TABLE mcp_tools RENAME COLUMN id TO "Id";
            END IF;
            IF EXISTS (SELECT 1 FROM information_schema.columns
                       WHERE table_name='mcp_tools' AND column_name='created_at') THEN
                ALTER TABLE mcp_tools RENAME COLUMN created_at TO "CreatedAt";
            END IF;
            IF EXISTS (SELECT 1 FROM information_schema.columns
                       WHERE table_name='mcp_tools' AND column_name='updated_at') THEN
                ALTER TABLE mcp_tools RENAME COLUMN updated_at TO "UpdatedAt";
            END IF;
        END$$;

        CREATE TABLE IF NOT EXISTS mcp_tools (
            "Id"                  uuid        PRIMARY KEY,
            owner_id              uuid        NOT NULL,
            signature_id          uuid        NOT NULL,
            name                  varchar(80) NOT NULL,
            display_name          varchar(120) NOT NULL DEFAULT '',
            description           text        NOT NULL DEFAULT '',
            default_prompt        text        NOT NULL DEFAULT '',
            enabled               boolean     NOT NULL DEFAULT TRUE,
            "CreatedAt"           timestamptz NOT NULL DEFAULT NOW(),
            "UpdatedAt"           timestamptz NOT NULL DEFAULT NOW()
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ix_mcp_tools_owner_name ON mcp_tools(owner_id, name);
        CREATE INDEX IF NOT EXISTS ix_mcp_tools_signature ON mcp_tools(signature_id);
        """);

    db.Database.ExecuteSqlRaw("""
        ALTER TABLE generations
            ADD COLUMN IF NOT EXISTS source       varchar(20) NOT NULL DEFAULT 'Wizard',
            ADD COLUMN IF NOT EXISTS mcp_tool_id  uuid;
        CREATE INDEX IF NOT EXISTS ix_generations_mcp_tool ON generations(mcp_tool_id);
        """);

    // Signature dependencies (component A's signature can depend on component
    // B's signature → A's effective signature unions A + B + transitives).
    // Composite PK (signature_id, depends_on_signature_id). Both FKs cascade
    // so a deleted signature can't leave orphan dependency rows on either side.
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS signature_dependencies (
            signature_id              uuid NOT NULL REFERENCES signatures("Id") ON DELETE CASCADE,
            depends_on_signature_id   uuid NOT NULL REFERENCES signatures("Id") ON DELETE CASCADE,
            PRIMARY KEY (signature_id, depends_on_signature_id),
            CHECK (signature_id <> depends_on_signature_id)
        );
        CREATE INDEX IF NOT EXISTS ix_signature_dependencies_target
            ON signature_dependencies(depends_on_signature_id);
        """);

    // Element relationships graph — output of the dedicated relationship
    // analysis step. Stored as JSON text on the signature; the runtime
    // serializer caps payload at 500_000 chars in the EF mapping. Empty
    // until the user runs the step.
    db.Database.ExecuteSqlRaw("""
        ALTER TABLE signatures
            ADD COLUMN IF NOT EXISTS relationships_json text NOT NULL DEFAULT '';
        """);

    // Generation shape shift — the function-catalogue architecture drops
    // the old per-phase script columns (setup_prompt, test_prompt,
    // setup_script, analyze_state_*, test_script, final_script) in favour
    // of three JSON artefacts: gathered_state_json (state functions'
    // snapshot), plan_json (planner LLM output), execution_envelope_json
    // (interpreter's terminal result). Plus a single free-text `prompt`
    // that replaces the old setup+test split.
    //
    // The pre-catalogue columns these replaced are dropped at the end of
    // this sequence, so no DROP NOT NULL dance is needed for them any more.
    db.Database.ExecuteSqlRaw("""
        ALTER TABLE generations
            ADD COLUMN IF NOT EXISTS prompt                   text,
            ADD COLUMN IF NOT EXISTS gathered_state_json      text,
            ADD COLUMN IF NOT EXISTS plan_json                text,
            ADD COLUMN IF NOT EXISTS execution_envelope_json  text;
        """);

    // High-level function catalogue — the design-time artifact the runtime
    // planner LLM composes at request time. `kind` splits into 'State'
    // (readers that fire during gatherInformation) and 'Action' (mutators
    // the planner sequences into a plan). `body` is a TypeScript Playwright
    // snippet executed inside a per-run harness that also exposes the
    // __mz* helpers.
    //
    // Casing follows the mcp_tools convention: EF quotes the inherited
    // Entity properties (Id/CreatedAt/UpdatedAt) verbatim, so those columns
    // are PascalCase-quoted while everything explicitly mapped via
    // HasColumnName is snake_case. `order` is a Postgres reserved word so it
    // needs quoting.
    // ExecuteSqlRaw passes the SQL through string.Format(sql, params) before
    // handing it to the provider. Any literal `{` or `}` in the body — like
    // the JSON DEFAULTs on parameters_schema and returns_schema — has to be
    // doubled to survive that pass, otherwise Format treats them as
    // placeholder starts and throws "input string was not in a correct
    // format". After the Format hop, Postgres receives the single braces
    // it actually wants.
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS signature_functions (
            "Id"               uuid          PRIMARY KEY,
            signature_id       uuid          NOT NULL REFERENCES signatures("Id") ON DELETE CASCADE,
            name               varchar(120)  NOT NULL,
            kind               varchar(20)   NOT NULL,
            description        text          NOT NULL DEFAULT '',
            parameters_schema  text          NOT NULL DEFAULT '{{"type":"object","properties":{{}},"required":[]}}',
            returns_schema     text          NOT NULL DEFAULT '{{"type":"null"}}',
            preconditions      text          NOT NULL DEFAULT '',
            body               text          NOT NULL DEFAULT '',
            "order"            integer       NOT NULL DEFAULT 0,
            "CreatedAt"        timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"        timestamptz   NOT NULL DEFAULT NOW()
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ix_signature_functions_sig_name
            ON signature_functions(signature_id, name);
        CREATE INDEX IF NOT EXISTS ix_signature_functions_sig_order
            ON signature_functions(signature_id, "order");
        """);

    // "Learn by watching": recording sessions + their raw event log, and the
    // provenance column that lets re-analysis keep recorded elements.
    // Column naming follows the EF mapping: "Id"/"CreatedAt"/"UpdatedAt" are
    // the unmapped (PascalCase) base-entity columns, everything else is
    // explicitly snake_case.
    db.Database.ExecuteSqlRaw("""
        ALTER TABLE signature_elements
            ADD COLUMN IF NOT EXISTS origin varchar(20) NOT NULL DEFAULT 'Source';

        CREATE TABLE IF NOT EXISTS recording_sessions (
            "Id"               uuid          PRIMARY KEY,
            owner_id           uuid          NOT NULL,
            signature_id       uuid          NOT NULL REFERENCES signatures("Id") ON DELETE CASCADE,
            label              varchar(200)  NOT NULL DEFAULT '',
            status             varchar(20)   NOT NULL,
            started_at         timestamptz   NOT NULL DEFAULT NOW(),
            ended_at           timestamptz   NULL,
            start_url          varchar(2000) NOT NULL DEFAULT '',
            allowed_origins    text          NOT NULL DEFAULT '[]',
            capture_bodies     boolean       NOT NULL DEFAULT TRUE,
            mask_all_inputs    boolean       NOT NULL DEFAULT FALSE,
            cdp_port           integer       NOT NULL DEFAULT 9222,
            target_id          varchar(200)  NOT NULL DEFAULT '',
            event_count        integer       NOT NULL DEFAULT 0,
            action_count       integer       NOT NULL DEFAULT 0,
            truncated          boolean       NOT NULL DEFAULT FALSE,
            error              text          NOT NULL DEFAULT '',
            episodes_json      text          NOT NULL DEFAULT '',
            proposal_json      text          NOT NULL DEFAULT '',
            applied_at         timestamptz   NULL,
            use_for_grounding  boolean       NOT NULL DEFAULT TRUE,
            "CreatedAt"        timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"        timestamptz   NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS ix_recording_sessions_sig_created
            ON recording_sessions(signature_id, "CreatedAt");
        CREATE INDEX IF NOT EXISTS ix_recording_sessions_owner_status
            ON recording_sessions(owner_id, status);

        CREATE TABLE IF NOT EXISTS recording_events (
            "Id"          uuid         PRIMARY KEY,
            session_id    uuid         NOT NULL REFERENCES recording_sessions("Id") ON DELETE CASCADE,
            seq           integer      NOT NULL,
            t_ms          bigint       NOT NULL,
            kind          varchar(20)  NOT NULL,
            action_id     varchar(64)  NULL,
            payload_json  text         NOT NULL DEFAULT '{{}}'
        );
        CREATE INDEX IF NOT EXISTS ix_recording_events_session_seq
            ON recording_events(session_id, seq);

        -- Bodies replaced by an automatic fix (a validation run; session_id = its id), so the author can undo it.
        CREATE TABLE IF NOT EXISTS function_body_history (
            "Id"          uuid         PRIMARY KEY,
            function_id   uuid         NOT NULL REFERENCES signature_functions("Id") ON DELETE CASCADE,
            signature_id  uuid         NOT NULL,
            session_id    uuid         NULL,
            body          text         NOT NULL,
            reason        text         NOT NULL DEFAULT '',
            "CreatedAt"   timestamptz  NOT NULL DEFAULT NOW(),
            "UpdatedAt"   timestamptz  NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS ix_function_body_history_function
            ON function_body_history(function_id, "CreatedAt");

        -- Where the time went in one operation (function check, gather + plan, run, validation run).
        CREATE TABLE IF NOT EXISTS run_traces (
            "Id"          uuid         PRIMARY KEY,
            owner_id      uuid         NOT NULL REFERENCES users("Id") ON DELETE CASCADE,
            kind          varchar(30)  NOT NULL,
            subject_id    uuid         NOT NULL,
            label         text         NOT NULL DEFAULT '',
            total_ms      bigint       NOT NULL DEFAULT 0,
            trace_json    text         NOT NULL DEFAULT '{{}}',
            "CreatedAt"   timestamptz  NOT NULL DEFAULT NOW(),
            "UpdatedAt"   timestamptz  NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS ix_run_traces_subject ON run_traces(subject_id, "CreatedAt");

        -- User intent (optional) and the analyzer's readback per session.
        ALTER TABLE recording_sessions
            ADD COLUMN IF NOT EXISTS label_is_auto boolean NOT NULL DEFAULT TRUE,
            ADD COLUMN IF NOT EXISTS intent        text    NOT NULL DEFAULT '',
            ADD COLUMN IF NOT EXISTS understanding text    NOT NULL DEFAULT '';

        -- "Learn automatically": an agent explores the attached tab for the
        -- minutes the author chose, one section (area + intent) at a time;
        -- each section is its own recording, analyzed on its own.
        CREATE TABLE IF NOT EXISTS autolearn_runs (
            "Id"              uuid          PRIMARY KEY,
            owner_id          uuid          NOT NULL,
            signature_id      uuid          NOT NULL REFERENCES signatures("Id") ON DELETE CASCADE,
            status            varchar(20)   NOT NULL,
            stop_reason       varchar(20)   NOT NULL DEFAULT 'None',
            start_url         varchar(2000) NOT NULL DEFAULT '',
            allowed_origins   text          NOT NULL DEFAULT '[]',
            focus             text          NOT NULL DEFAULT '',
            budget_minutes    integer       NOT NULL DEFAULT 10,
            risk_accepted_at  timestamptz   NOT NULL DEFAULT NOW(),
            cost_usd          numeric(18,8) NOT NULL DEFAULT 0,
            error             text          NOT NULL DEFAULT '',
            started_at        timestamptz   NOT NULL DEFAULT NOW(),
            explored_at       timestamptz   NULL,
            finished_at       timestamptz   NULL,
            "CreatedAt"       timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"       timestamptz   NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS ix_autolearn_runs_signature ON autolearn_runs(signature_id, "CreatedAt");
        CREATE INDEX IF NOT EXISTS ix_autolearn_runs_owner_status ON autolearn_runs(owner_id, status);

        CREATE TABLE IF NOT EXISTS autolearn_sections (
            "Id"            uuid          PRIMARY KEY,
            run_id          uuid          NOT NULL REFERENCES autolearn_runs("Id") ON DELETE CASCADE,
            ordinal         integer       NOT NULL DEFAULT 0,
            area            varchar(120)  NOT NULL DEFAULT '',
            intent          varchar(500)  NOT NULL DEFAULT '',
            part            integer       NOT NULL DEFAULT 1,
            outcome         varchar(20)   NOT NULL DEFAULT 'Open',
            summary         text          NOT NULL DEFAULT '',
            learned         text          NOT NULL DEFAULT '',
            note            text          NOT NULL DEFAULT '',
            recording_id    uuid          NULL,
            action_count    integer       NOT NULL DEFAULT 0,
            analysis        varchar(20)   NOT NULL DEFAULT 'None',
            analysis_error  text          NOT NULL DEFAULT '',
            started_at      timestamptz   NOT NULL DEFAULT NOW(),
            finished_at     timestamptz   NULL,
            "CreatedAt"     timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"     timestamptz   NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS ix_autolearn_sections_run ON autolearn_sections(run_id, ordinal);

        -- The auto-learn section a recording captured; null for the user's own recordings.
        ALTER TABLE recording_sessions
            ADD COLUMN IF NOT EXISTS autolearn_section_id uuid NULL;

        -- AutoPilot: why learning from the recording by itself did not work.
        ALTER TABLE recording_sessions
            ADD COLUMN IF NOT EXISTS learn_error text NOT NULL DEFAULT '';

        -- An auto-learn run is driven from inside the API: one still marked
        -- live after a restart has nothing behind it.
        UPDATE autolearn_sections
           SET outcome = 'CutShort',
               note    = 'The API restarted while this section was being recorded.',
               finished_at = NOW()
         WHERE outcome = 'Open';
        UPDATE autolearn_sections
           SET analysis = 'Failed',
               analysis_error = 'The API restarted before this section was analyzed.'
         WHERE analysis IN ('Queued', 'Running');
        UPDATE autolearn_runs
           SET status = 'Failed',
               error  = 'The API restarted while this run was going.',
               explored_at = COALESCE(explored_at, NOW()),
               finished_at = NOW()
         WHERE status IN ('Running', 'Analyzing');

        -- "Validate": an agent runs each catalogue function on its own in the
        -- attached tab, checks what it did and fixes the body when it did not.
        CREATE TABLE IF NOT EXISTS validation_runs (
            "Id"              uuid          PRIMARY KEY,
            owner_id          uuid          NOT NULL,
            signature_id      uuid          NOT NULL REFERENCES signatures("Id") ON DELETE CASCADE,
            status            varchar(20)   NOT NULL,
            start_url         varchar(2000) NOT NULL DEFAULT '',
            allowed_origins   text          NOT NULL DEFAULT '[]',
            hint              text          NOT NULL DEFAULT '',
            risk_accepted_at  timestamptz   NOT NULL DEFAULT NOW(),
            cost_usd          numeric(18,8) NOT NULL DEFAULT 0,
            error             text          NOT NULL DEFAULT '',
            started_at        timestamptz   NOT NULL DEFAULT NOW(),
            finished_at       timestamptz   NULL,
            "CreatedAt"       timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"       timestamptz   NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS ix_validation_runs_signature ON validation_runs(signature_id, "CreatedAt");
        CREATE INDEX IF NOT EXISTS ix_validation_runs_owner_status ON validation_runs(owner_id, status);

        CREATE TABLE IF NOT EXISTS validation_functions (
            "Id"            uuid          PRIMARY KEY,
            run_id          uuid          NOT NULL REFERENCES validation_runs("Id") ON DELETE CASCADE,
            function_id     uuid          NOT NULL,
            name            varchar(120)  NOT NULL DEFAULT '',
            kind            varchar(10)   NOT NULL DEFAULT '',
            ordinal         integer       NOT NULL DEFAULT 0,
            verdict         varchar(20)   NOT NULL DEFAULT 'Pending',
            summary         text          NOT NULL DEFAULT '',
            problem         text          NOT NULL DEFAULT '',
            runs            integer       NOT NULL DEFAULT 0,
            passing_runs    integer       NOT NULL DEFAULT 0,
            body_before     text          NOT NULL DEFAULT '',
            body_after      text          NOT NULL DEFAULT '',
            undone          boolean       NOT NULL DEFAULT FALSE,
            started_at      timestamptz   NULL,
            finished_at     timestamptz   NULL,
            "CreatedAt"     timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"     timestamptz   NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS ix_validation_functions_run ON validation_functions(run_id, ordinal);

        -- A validation is driven from inside the API: one still marked live
        -- after a restart has nothing behind it. A body changed by the function
        -- being validated was never confirmed: put the old one back.
        UPDATE signature_functions sf
           SET body = h.body, "UpdatedAt" = NOW()
          FROM validation_functions vf
          JOIN function_body_history h ON h.session_id = vf.run_id AND h.function_id = vf.function_id
         WHERE vf.verdict = 'Running' AND sf."Id" = vf.function_id;
        DELETE FROM function_body_history h
         USING validation_functions vf
         WHERE vf.verdict = 'Running' AND h.session_id = vf.run_id AND h.function_id = vf.function_id;
        UPDATE validation_functions
           SET verdict = 'NotReached',
               problem = 'The API restarted while this function was being validated.',
               finished_at = NOW()
         WHERE verdict IN ('Pending', 'Running');
        UPDATE validation_runs
           SET status = 'Failed',
               error  = 'The API restarted while this validation was going.',
               finished_at = NOW()
         WHERE status = 'Running';

        -- A recorder is an in-process child of the API. If the API went down
        -- mid-session the process died with it, so any session still marked
        -- live is an orphan.
        UPDATE recording_sessions
           SET status = 'Failed',
               error  = 'The API restarted while this recording was in progress.',
               ended_at = NOW()
         WHERE status IN ('Recording', 'Stopping');
        """);

    // Per-user settings. Today it holds only the CDP attachment — which port
    // Chrome is debugging on and which tab (by CDP targetId) MAZDA drives.
    // Before this, every harness took the first page Chrome reported, which is
    // arbitrary once more than one tab is open.
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS user_settings (
            "Id"                 uuid          PRIMARY KEY,
            user_id              uuid          NOT NULL,
            cdp_port             integer       NOT NULL DEFAULT 9222,
            attached_target_id   varchar(200)  NOT NULL DEFAULT '',
            attached_title       varchar(500)  NOT NULL DEFAULT '',
            attached_url         varchar(2000) NOT NULL DEFAULT '',
            "CreatedAt"          timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"          timestamptz   NOT NULL DEFAULT NOW()
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ix_user_settings_user ON user_settings(user_id);
        """);

    // The LLM connection chosen in Settings: one row for the installation.
    // Empty fields fall back to .env (LLM_*, CLAUDE_BRIDGE_*).
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS llm_settings (
            "Id"                    uuid          PRIMARY KEY,
            provider                varchar(30)   NOT NULL DEFAULT '',
            openai_base_url         varchar(2000) NOT NULL DEFAULT '',
            openai_api_key          varchar(2000) NOT NULL DEFAULT '',
            openai_analyzer_model   varchar(200)  NOT NULL DEFAULT '',
            openai_generator_model  varchar(200)  NOT NULL DEFAULT '',
            claude_bridge_url       varchar(2000) NOT NULL DEFAULT '',
            claude_analyzer_model   varchar(200)  NOT NULL DEFAULT '',
            claude_generator_model  varchar(200)  NOT NULL DEFAULT '',
            timeout_seconds         integer       NOT NULL DEFAULT 0,
            "CreatedAt"             timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"             timestamptz   NOT NULL DEFAULT NOW()
        );
        -- Price list for estimating API-key costs; empty = built-in defaults.
        ALTER TABLE llm_settings ADD COLUMN IF NOT EXISTS prices_json text NOT NULL DEFAULT '';
        -- How Claude Code runs when learning automatically; empty = default,
        -- and a stop percentage of 0 never stops for the 5-hour limit.
        ALTER TABLE llm_settings
            ADD COLUMN IF NOT EXISTS claude_agent_model                     varchar(200) NOT NULL DEFAULT '',
            ADD COLUMN IF NOT EXISTS claude_agent_effort                    varchar(20)  NOT NULL DEFAULT '',
            ADD COLUMN IF NOT EXISTS claude_agent_stop_at_five_hour_percent integer      NOT NULL DEFAULT 0;
        -- The Codex CLI provider (same bridge): models, and how it learns
        -- automatically. Empty = Codex's own default.
        ALTER TABLE llm_settings
            ADD COLUMN IF NOT EXISTS codex_analyzer_model                  varchar(200) NOT NULL DEFAULT '',
            ADD COLUMN IF NOT EXISTS codex_generator_model                 varchar(200) NOT NULL DEFAULT '',
            ADD COLUMN IF NOT EXISTS codex_agent_model                     varchar(200) NOT NULL DEFAULT '',
            ADD COLUMN IF NOT EXISTS codex_agent_effort                    varchar(20)  NOT NULL DEFAULT '',
            ADD COLUMN IF NOT EXISTS codex_agent_stop_at_five_hour_percent integer      NOT NULL DEFAULT 0;

        -- The LLM usage ledger: one row per call, exactly as the provider
        -- reported it. Never pruned. owner_id is null for calls nothing
        -- attributed.
        CREATE TABLE IF NOT EXISTS llm_calls (
            "Id"                uuid          PRIMARY KEY,
            owner_id            uuid          NULL REFERENCES users("Id") ON DELETE CASCADE,
            kind                varchar(40)   NOT NULL DEFAULT '',
            subject_id          uuid          NULL,
            subject_label       varchar(300)  NOT NULL DEFAULT '',
            purpose             varchar(100)  NOT NULL DEFAULT '',
            trace_id            uuid          NULL,
            provider            varchar(30)   NOT NULL DEFAULT '',
            model               varchar(200)  NOT NULL DEFAULT '',
            resolved_model      varchar(200)  NOT NULL DEFAULT '',
            input_tokens        bigint        NOT NULL DEFAULT 0,
            cache_read_tokens   bigint        NOT NULL DEFAULT 0,
            cache_write_tokens  bigint        NOT NULL DEFAULT 0,
            output_tokens       bigint        NOT NULL DEFAULT 0,
            reasoning_tokens    bigint        NOT NULL DEFAULT 0,
            cost_usd            numeric(18,8) NULL,
            cost_source         varchar(20)   NOT NULL DEFAULT 'unknown',
            prices_json         text          NOT NULL DEFAULT '',
            duration_ms         bigint        NOT NULL DEFAULT 0,
            ok                  boolean       NOT NULL DEFAULT TRUE,
            error               varchar(2000) NOT NULL DEFAULT '',
            "CreatedAt"         timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"         timestamptz   NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS ix_llm_calls_owner_created ON llm_calls(owner_id, "CreatedAt");
        CREATE INDEX IF NOT EXISTS ix_llm_calls_subject ON llm_calls(subject_id);
        """);

    // Collapse mcp_tools' setup/test prompt pair into one default_prompt.
    // The pair dated from when a run was two LLM calls (fixtures, then
    // assertions); under the function catalogue there is a single planner
    // prompt, and the invoke handler was concatenating the two with a blank
    // line before anything read them.
    //
    // Backfill preserves that same concatenation so existing tools keep
    // behaving identically, then drops the old columns. Self-contained and
    // idempotent: the backfill is guarded on the old columns still existing,
    // so a second boot is a no-op.
    db.Database.ExecuteSqlRaw("""
        ALTER TABLE mcp_tools
            ADD COLUMN IF NOT EXISTS default_prompt text NOT NULL DEFAULT '';

        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM information_schema.columns
                       WHERE table_name='mcp_tools' AND column_name='default_setup_prompt') THEN
                UPDATE mcp_tools
                   SET default_prompt = TRIM(BOTH E'\n' FROM
                        COALESCE(default_setup_prompt, '') ||
                        CASE WHEN COALESCE(default_setup_prompt,'') <> ''
                              AND COALESCE(default_test_prompt,'')  <> ''
                             THEN E'\n\n' ELSE '' END ||
                        COALESCE(default_test_prompt, ''))
                 WHERE default_prompt = '';
            END IF;
        END$$;

        ALTER TABLE mcp_tools
            DROP COLUMN IF EXISTS default_setup_prompt,
            DROP COLUMN IF EXISTS default_test_prompt;
        """);

    // Workspaces: folders of signatures (and of other workspaces), one per
    // section of an app. A signature sits in at most one; runs and MCP tools
    // can target a workspace instead of a signature, so their signature
    // column becomes optional. Generations never mapped SignatureId by name,
    // so its column is the PascalCase EF default; both spellings are checked.
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS workspaces (
            "Id"          uuid          PRIMARY KEY,
            owner_id      uuid          NOT NULL,
            parent_id     uuid          NULL REFERENCES workspaces("Id") ON DELETE SET NULL,
            name          varchar(120)  NOT NULL,
            description   text          NOT NULL DEFAULT '',
            "CreatedAt"   timestamptz   NOT NULL DEFAULT NOW(),
            "UpdatedAt"   timestamptz   NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS "IX_workspaces_owner_id_parent_id" ON workspaces(owner_id, parent_id);

        ALTER TABLE signatures
            ADD COLUMN IF NOT EXISTS workspace_id uuid NULL REFERENCES workspaces("Id") ON DELETE SET NULL;
        CREATE INDEX IF NOT EXISTS "IX_signatures_workspace_id" ON signatures(workspace_id);

        ALTER TABLE generations
            ADD COLUMN IF NOT EXISTS workspace_id uuid NULL,
            ADD COLUMN IF NOT EXISTS scope_json   text NULL;
        CREATE INDEX IF NOT EXISTS "IX_generations_workspace_id" ON generations(workspace_id);

        ALTER TABLE mcp_tools
            ADD COLUMN IF NOT EXISTS workspace_id uuid NULL;
        ALTER TABLE mcp_tools ALTER COLUMN signature_id DROP NOT NULL;

        DO $$
        BEGIN
            IF EXISTS (SELECT 1 FROM information_schema.columns
                       WHERE table_name='generations' AND column_name='SignatureId') THEN
                ALTER TABLE generations ALTER COLUMN "SignatureId" DROP NOT NULL;
            END IF;
            IF EXISTS (SELECT 1 FROM information_schema.columns
                       WHERE table_name='generations' AND column_name='signature_id') THEN
                ALTER TABLE generations ALTER COLUMN signature_id DROP NOT NULL;
            END IF;
        END$$;
        """);

    // ── Retire the pre-catalogue schema ──────────────────────────────
    // Every column below belonged to the Setup / Analyze-state / Test /
    // Merge wizard that the function catalogue replaced. Nothing in the EF
    // model maps them and no query reads them, so they are dead weight that
    // also keeps setting the "unmapped column still referenced by an
    // unguarded ALTER" trap.
    //
    // MUST STAY LAST in this sequence — an earlier block that still added or
    // widened one of these would be undone on the same boot.
    //
    // DROP COLUMN IF EXISTS is idempotent, so this is a no-op from the second
    // startup onward and on any freshly-created database. It is, however, a
    // one-way door for existing data in those columns.
    db.Database.ExecuteSqlRaw("""
        ALTER TABLE signatures
            DROP COLUMN IF EXISTS last_setup_prompt,
            DROP COLUMN IF EXISTS last_test_prompt,
            DROP COLUMN IF EXISTS last_setup_script,
            DROP COLUMN IF EXISTS last_test_script,
            DROP COLUMN IF EXISTS last_final_script,
            DROP COLUMN IF EXISTS last_analyze_state_script,
            DROP COLUMN IF EXISTS last_analyze_state_raw_output,
            DROP COLUMN IF EXISTS last_analyze_state_json,
            DROP COLUMN IF EXISTS last_analyze_state_scope;

        ALTER TABLE generations
            ADD COLUMN IF NOT EXISTS forensics_json text;

        ALTER TABLE generations
            DROP COLUMN IF EXISTS setup_prompt,
            DROP COLUMN IF EXISTS test_prompt,
            DROP COLUMN IF EXISTS setup_script,
            DROP COLUMN IF EXISTS test_script,
            DROP COLUMN IF EXISTS final_script,
            DROP COLUMN IF EXISTS analyze_state_script,
            DROP COLUMN IF EXISTS analyze_state_raw_output,
            DROP COLUMN IF EXISTS analyze_state_json,
            DROP COLUMN IF EXISTS analyze_state_scope;
        """);
}

app.UseExceptionHandler();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Give live "learn by watching" recorders a chance to flush on shutdown.
app.Lifetime.ApplicationStopping.Register(() =>
{
    app.Services.GetRequiredService<Mazda.Application.Modules.AutoLearn.AutoLearnLive>().CancelAll();
    app.Services.GetRequiredService<Mazda.Application.Modules.Validation.ValidationLive>().CancelAll();
    app.Services.GetRequiredService<Mazda.Application.Common.Abstractions.IRecordingHost>().StopAll();
});

// AutoPilot recordings that ended while the API was down (or mid-analysis) are learned from now.
app.Lifetime.ApplicationStarted.Register(() =>
    app.Services.GetRequiredService<Mazda.Application.Modules.Recordings.AutoPilotLearning>().LearnPending());

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "mazda-api" }));
app.MapMazdaEndpoints();
// Mount the MCP Streamable-HTTP transport under /api/mcp so the management
// SPA can keep /mcp for the in-browser UI. Auth is JWT-bearer just like the
// REST API — MCP clients send the user's Mazda token.
app.MapMcp("/api/mcp");
// "Learn automatically": the browser tools of a running auto-learn task (bearer = that task's token).
app.MapAutoLearnMcp();

app.Run();
