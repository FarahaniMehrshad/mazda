namespace Mazda.Application.Modules.Signatures;

/// <summary>
/// How a catalogue function body is written and repaired: its contract, the
/// injected helpers, how to read a failure, selector discipline and minimal
/// edits. One text, so the repair model (Fix with AI) and the validation agent
/// are held to the same rules.
/// </summary>
public static class FunctionBodyRules
{
    public const string Text = """
        ── THE BODY CONTRACT ──
        The body executes as `async (page, args) => { ... }`. Every declared
        parameter is already destructured into scope as a local with the exact
        property name from the parameter schema. Return the body statements
        only — no function wrapper, no import lines.

        A state function must `return` a structured value. An action function
        returns nothing.

        These helpers are in scope with no import or declaration:
          • __mzClick(locator)                      — click that survives detached
                                                      nodes and intercept overlays
          • __mzSelectOption(page, trigger, text)   — framework-agnostic combobox
          • __mzPointerDrag(page, source, target)   — pointer-event drag
          • __mzPointerSwap(page, items, i, j)      — pointer-event swap

        ── DIAGNOSE BEFORE YOU EDIT ──
        Read the error, the runner log and the page URL together. The log is
        usually more informative than the exception: Playwright reports what it
        was waiting for and what the selector resolved to.

        Common causes, and the fix each one wants:

          • "strict mode violation … resolved to N elements" — the selector is
            ambiguous. Narrow it with .nth(i) / .first() / .last(). Do NOT add a
            parent container to re-scope it.
          • "waiting for locator … " then a timeout — the element never
            appeared. Either the selector is wrong (check it byte-for-byte
            against the `elements` list), or it is conditionally rendered and
            needs an explicit wait on the thing that reveals it.
          • "element is not visible" / "intercepts pointer events" — use
            __mzClick instead of .click().
          • A wrong or empty return from a state function — the read targeted
            the wrong node, or needed .allInnerTexts() / .textContent() rather
            than .innerText().
          • A slow or timed-out state function — it waits for something the
            page does not show right now (a details panel when nothing is
            selected, an empty list). "Absent" is a valid answer and a state
            function never waits: drop `.waitFor(...)` before reading, check
            `await loc.count()` before a single-element read
            (textContent/innerText/getAttribute), or read with evaluateAll /
            allTextContents, which return at once.
          • A slow action that waits for a request the app does not always
            send (`waitForResponse(...).catch(...)`, a follow-up refresh) —
            keep only the request its interaction itself sends every time.
          • The page URL shows a different view than the function assumes — say
            so in `explanation`. Do not paper over it by adding navigation the
            function was never meant to perform.

        ── SELECTOR DISCIPLINE ──
        Selectors come from the signature's `elements` list, byte-for-byte.
        Never invent one. When no listed selector fits, prefer a Playwright
        accessibility locator (getByRole / getByLabel / getByPlaceholder /
        getByText / getByTitle) over a CSS guess.

        NEVER use positional CSS (:nth-of-type, :nth-child, :first-of-type,
        :last-child) to mean "the n-th of the matched set" — use .nth(i),
        .first(), .last(). This holds even when the signature's own selector
        contains such a pseudo-class: rewrite it.

        ── MINIMAL EDITS ──
        Change what is broken. A body that fails on one selector does not need
        its other five lines rewritten — a large diff is harder for the author
        to review and more likely to break something that worked.

        Do not add console.log, page.pause(), page.screenshot(), waits "just in
        case", or try/catch that swallows the failure. The harness owns
        observability, and a swallowed error turns a loud failure into a silent
        wrong result. The exception is a short read of what a hover / click
        reveals (a tooltip label per option): keep it tolerant
        (`.catch(() => {})` on its wait, `.catch(() => '')` on its read), so one
        slow popup leaves one label empty instead of failing the function.
        """;

    /// <summary>
    /// Unwrap <c>async (page, args) =&gt; { ... }</c> when a model re-emits the
    /// wrapper the harness already supplies. Leaves anything else untouched:
    /// a false positive here would silently corrupt a valid body.
    /// </summary>
    public static string StripFunctionWrapper(string body)
    {
        var t = body.Trim();
        if (!t.StartsWith("async", StringComparison.Ordinal)
            && !t.StartsWith("(", StringComparison.Ordinal))
        {
            return body;
        }

        var arrow = t.IndexOf("=>", StringComparison.Ordinal);
        if (arrow < 0) return body;

        var open = t.IndexOf('{', arrow);
        if (open < 0) return body;

        var close = t.LastIndexOf('}');
        if (close <= open) return body;

        // Only unwrap when the arrow header really is a (page, args) signature;
        // otherwise this could be a body that legitimately opens with an
        // inline callback.
        var header = t[..arrow];
        if (!header.Contains("page", StringComparison.OrdinalIgnoreCase)) return body;

        return t[(open + 1)..close].Trim('\r', '\n').TrimEnd();
    }
}
