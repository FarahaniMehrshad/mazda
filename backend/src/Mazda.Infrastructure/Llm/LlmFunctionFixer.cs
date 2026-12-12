using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAI.Chat;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.Signatures;
using Mazda.Domain.Modules.Signatures;

namespace Mazda.Infrastructure.Llm;

/// <summary>
/// Repairs one function body that failed against the live page.
///
/// The catalogue generator writes bodies blind — it has the signature but has
/// never watched the code run. This one gets the thing the generator lacked:
/// what actually happened. That makes it a materially easier problem, so the
/// prompt pushes hard toward a minimal, targeted edit rather than a rewrite.
///
/// Body only. Schemas are out of scope (see <see cref="IFunctionFixer"/>).
/// </summary>
public class LlmFunctionFixer(ILlmGateway llm) : IFunctionFixer
{
    private static readonly string SystemPrompt = """
        You are Mazda's function REPAIR engineer. A single high-level function
        from a component's catalogue was executed against a real browser page
        and it failed. You receive the function, the signature it belongs to,
        and exactly what went wrong. You return a corrected body.

        ── READING THE FAILURE ──
        `failure.pageSnapshot`, when present, is a text snapshot of the live page
        at the moment the body threw: the page URL, requests that failed or
        returned 4xx/5xx (with bodies), console errors, form values, and the page's
        accessibility tree. Trust it over assumptions: if the element your fix
        would target is not in the tree, the page is in a different state than the
        body expects, and a different selector will not help.

        ── OUTPUT FORMAT ──
        JSON ONLY. No prose outside the JSON. No markdown fences.

        {
          "explanation": "1-2 sentences: what was actually wrong. Name the
                          concrete cause, not a restatement of the error.",
          "body":        "the corrected TypeScript body, complete"
        }

        ── WHAT YOU MAY CHANGE ──
        The BODY, and only the body. You must NOT change the function's name,
        kind, parameters or return schema — the author's arguments and the
        runtime planner's contract are both built on those. If the only real
        fix would require a new parameter, do not invent one: return the body
        unchanged and say so in `explanation`.
        """ + "\n\n" + FunctionBodyRules.Text + "\n\n" + """
        If you genuinely cannot determine a fix from the evidence, return the
        body unchanged and use `explanation` to say what additional information
        would settle it.
        """;

    public async Task<FunctionFixResult> FixAsync(
        Signature signature,
        IReadOnlyList<Signature>? dependencies,
        SignatureFunction function,
        FunctionFailureContext failure,
        string? userHint,
        CancellationToken ct = default)
    {
        var chat = await llm.ChatAsync(LlmTier.Generator, "fix function", ct);

        var payload = JsonSerializer.Serialize(new
        {
            function = new
            {
                name = function.Name,
                kind = function.Kind.ToString().ToLowerInvariant(),
                description = function.Description,
                parametersJsonSchema = TryParse(function.ParametersJsonSchema),
                returnsJsonSchema = TryParse(function.ReturnsJsonSchema),
                preconditions = string.IsNullOrWhiteSpace(function.Preconditions)
                    ? null : function.Preconditions,
                body = function.Body,
            },
            failure = new
            {
                errorKind = failure.ErrorKind,
                errorMessage = failure.ErrorMessage,
                calledWithArgs = TryParse(failure.ArgsJson),
                pageUrl = failure.PageUrl,
                pageTitle = failure.PageTitle,
                // What the page looked like when the body threw: failing
                // requests, console errors, form values, accessibility tree.
                // Often shows the selector's real target (or its absence).
                pageSnapshot = Trim(failure.FailureReport, 9000),
                runnerLog = Trim(failure.LogTail, 4000),
                stack = Trim(failure.ErrorStack, 1500),
            },
            signature = new
            {
                name = signature.Name,
                type = signature.Type,
                humanDescription = signature.HumanDescription,
                elements = signature.Elements
                    .OrderBy(e => e.Order)
                    .Select(e => new
                    {
                        selector = e.ElementSelector,
                        category = e.Category.ToString().ToLowerInvariant(),
                        elementType = e.ElementType,
                        description = e.ElementDescription,
                        logic = string.IsNullOrWhiteSpace(e.ElementLogic) ? null : e.ElementLogic,
                    }),
                relationships = TryParse(signature.RelationshipsJson),
            },
            // Sibling functions are context, not targets: seeing how a working
            // function selects the same rows is often the whole answer.
            siblingFunctions = signature.Functions
                .Where(f => f.Id != function.Id)
                .OrderBy(f => f.Order)
                .Select(f => new
                {
                    name = f.Name,
                    kind = f.Kind.ToString().ToLowerInvariant(),
                    description = f.Description,
                    body = f.Body,
                }),
            dependencies = dependencies is null || dependencies.Count == 0
                ? null
                : dependencies.Select(d => new
                {
                    name = d.Name,
                    elements = d.Elements.OrderBy(e => e.Order).Select(e => new
                    {
                        selector = e.ElementSelector,
                        elementType = e.ElementType,
                        description = e.ElementDescription,
                    }),
                }),
        }, new JsonSerializerOptions { WriteIndented = true });

        var hintBlock = string.IsNullOrWhiteSpace(userHint)
            ? string.Empty
            : $"\n\nThe author added this note. Treat it as authoritative about " +
              $"intent and about the app's behaviour — they have seen the page " +
              $"and you have not:\n\"\"\"\n{userHint.Trim()}\n\"\"\"";

        var sourceBlock = string.IsNullOrWhiteSpace(signature.SourceCode)
            ? string.Empty
            : $"\n\nComponent source (grounding — do NOT lift selectors from here; " +
              $"use it to understand intent and valid values):\n" +
              $"```tsx\n{signature.SourceCode}\n```";

        var userMsg =
            $"Repair the body of `{function.Name}`. Change only what the failure " +
            $"shows to be broken.\n\n{payload}{hintBlock}{sourceBlock}";

        var completion = await chat.CompleteChatSafeAsync(
            new List<ChatMessage>
            {
                new SystemChatMessage(SystemPrompt),
                new UserChatMessage(userMsg),
            },
            new ChatCompletionOptions
            {
                ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat(),
            },
            ct);

        var raw = LlmComponentAnalyzer.StripCodeFences(completion.TextOr("{}"));
        var tokens = completion.Tokens;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            var body = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String
                ? b.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(body))
            {
                throw new InvalidOperationException(
                    "The repair model returned no replacement body.");
            }

            // Models sometimes wrap the body back into the arrow function they
            // were told about. Unwrapping is safer than rejecting — the intent
            // is unambiguous and a retry costs the user another slow round-trip.
            body = StripFunctionWrapper(body!);

            var explanation = root.TryGetProperty("explanation", out var e)
                              && e.ValueKind == JsonValueKind.String
                ? e.GetString() ?? string.Empty
                : string.Empty;

            return new FunctionFixResult(body, explanation.Trim(), tokens);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                "The repair model returned non-JSON content. First 200 chars: " +
                raw[..Math.Min(200, raw.Length)], ex);
        }
    }

    /// <summary>Unwrap <c>async (page, args) =&gt; { ... }</c>; see <see cref="FunctionBodyRules.StripFunctionWrapper"/>.</summary>
    internal static string StripFunctionWrapper(string body) => FunctionBodyRules.StripFunctionWrapper(body);

    private static JsonElement? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        // Keep the TAIL of a log — the failure is at the end.
        return s.Length <= max ? s : "…" + s[^max..];
    }
}
