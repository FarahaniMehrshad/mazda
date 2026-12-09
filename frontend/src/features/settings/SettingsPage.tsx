import { useEffect, useId, useMemo, useState, type CSSProperties, type ReactNode } from "react";
import { TopBar } from "@/shared/components/TopBar";
import { ScreenShell, BtnPrimary, BtnGhost, Pill } from "@/shared/components/Primitives";
import { ApiError } from "@/shared/api/client";
import { Select } from "@/shared/components/Select";
import {
  useLlmSettings,
  useSaveLlmSettings,
  useTestLlm,
  CLAUDE_EFFORTS,
  CODEX_EFFORTS,
  providerName,
  type ClaudeEffort,
  type CodexEffort,
  type LlmPrice,
  type LlmProvider,
  type LlmSettingsDto,
  type LlmTestResult,
  type UpdateLlmSettings,
} from "./api";

/** Form state: what will be saved. Empty fields fall back to .env. */
interface Form {
  provider: LlmProvider;
  openAiBaseUrl: string;
  openAiApiKey: string;
  clearOpenAiApiKey: boolean;
  openAiAnalyzerModel: string;
  openAiGeneratorModel: string;
  claudeBridgeUrl: string;
  claudeAnalyzerModel: string;
  claudeGeneratorModel: string;
  claudeAgentModel: string;
  claudeAgentEffort: "" | ClaudeEffort;
  claudeAgentStopAtFiveHourPercent: string;
  codexAnalyzerModel: string;
  codexGeneratorModel: string;
  codexAgentModel: string;
  codexAgentEffort: "" | CodexEffort;
  codexAgentStopAtFiveHourPercent: string;
  timeoutSeconds: string;
}

function toForm(d: LlmSettingsDto): Form {
  return {
    provider: d.provider || d.defaults.provider,
    openAiBaseUrl: d.openAiBaseUrl,
    openAiApiKey: "",
    clearOpenAiApiKey: false,
    openAiAnalyzerModel: d.openAiAnalyzerModel,
    openAiGeneratorModel: d.openAiGeneratorModel,
    claudeBridgeUrl: d.claudeBridgeUrl,
    claudeAnalyzerModel: d.claudeAnalyzerModel,
    claudeGeneratorModel: d.claudeGeneratorModel,
    claudeAgentModel: d.claudeAgentModel,
    claudeAgentEffort: d.claudeAgentEffort,
    claudeAgentStopAtFiveHourPercent: d.claudeAgentStopAtFiveHourPercent > 0 ? String(d.claudeAgentStopAtFiveHourPercent) : "",
    codexAnalyzerModel: d.codexAnalyzerModel,
    codexGeneratorModel: d.codexGeneratorModel,
    codexAgentModel: d.codexAgentModel,
    codexAgentEffort: d.codexAgentEffort,
    codexAgentStopAtFiveHourPercent: d.codexAgentStopAtFiveHourPercent > 0 ? String(d.codexAgentStopAtFiveHourPercent) : "",
    timeoutSeconds: d.timeoutSeconds > 0 ? String(d.timeoutSeconds) : "",
  };
}

/**
 * Only the selected provider's fields are saved; the hidden card's fields go
 * back to their saved values, so a stray edit there can't block the save.
 */
function onlyActive(f: Form, saved: Form): Form {
  const out = { ...f };
  if (f.provider !== "openai") {
    out.openAiBaseUrl = saved.openAiBaseUrl;
    out.openAiApiKey = "";
    out.clearOpenAiApiKey = false;
    out.openAiAnalyzerModel = saved.openAiAnalyzerModel;
    out.openAiGeneratorModel = saved.openAiGeneratorModel;
  }
  // Claude Code and Codex share the bridge.
  if (f.provider === "openai") out.claudeBridgeUrl = saved.claudeBridgeUrl;
  if (f.provider !== "claude-code") {
    out.claudeAnalyzerModel = saved.claudeAnalyzerModel;
    out.claudeGeneratorModel = saved.claudeGeneratorModel;
    out.claudeAgentModel = saved.claudeAgentModel;
    out.claudeAgentEffort = saved.claudeAgentEffort;
    out.claudeAgentStopAtFiveHourPercent = saved.claudeAgentStopAtFiveHourPercent;
  }
  if (f.provider !== "codex") {
    out.codexAnalyzerModel = saved.codexAnalyzerModel;
    out.codexGeneratorModel = saved.codexGeneratorModel;
    out.codexAgentModel = saved.codexAgentModel;
    out.codexAgentEffort = saved.codexAgentEffort;
    out.codexAgentStopAtFiveHourPercent = saved.codexAgentStopAtFiveHourPercent;
  }
  return out;
}

/** A stop percentage from the form: 1–100, or 0 for never. */
function percent(v: string): number {
  const n = Number(v);
  return Number.isFinite(n) && n > 0 ? Math.min(100, Math.round(n)) : 0;
}

function toBody(f: Form): UpdateLlmSettings {
  const t = Number(f.timeoutSeconds);
  return {
    provider: f.provider,
    openAiBaseUrl: f.openAiBaseUrl.trim(),
    openAiApiKey: f.openAiApiKey.trim(),
    clearOpenAiApiKey: f.clearOpenAiApiKey,
    openAiAnalyzerModel: f.openAiAnalyzerModel.trim(),
    openAiGeneratorModel: f.openAiGeneratorModel.trim(),
    claudeBridgeUrl: f.claudeBridgeUrl.trim(),
    claudeAnalyzerModel: f.claudeAnalyzerModel.trim(),
    claudeGeneratorModel: f.claudeGeneratorModel.trim(),
    claudeAgentModel: f.claudeAgentModel.trim(),
    claudeAgentEffort: f.claudeAgentEffort,
    claudeAgentStopAtFiveHourPercent: percent(f.claudeAgentStopAtFiveHourPercent),
    codexAnalyzerModel: f.codexAnalyzerModel.trim(),
    codexGeneratorModel: f.codexGeneratorModel.trim(),
    codexAgentModel: f.codexAgentModel.trim(),
    codexAgentEffort: f.codexAgentEffort,
    codexAgentStopAtFiveHourPercent: percent(f.codexAgentStopAtFiveHourPercent),
    timeoutSeconds: Number.isFinite(t) && t > 0 ? Math.round(t) : 0,
  };
}

export function SettingsPage() {
  const q = useLlmSettings();
  const save = useSaveLlmSettings();
  const test = useTestLlm();
  const [form, setForm] = useState<Form | null>(null);
  const [saved, setSaved] = useState<Form | null>(null);
  const [testResult, setTestResult] = useState<LlmTestResult | null>(null);
  const [err, setErr] = useState<string | null>(null);

  useEffect(() => {
    if (q.data && !form) {
      const f = toForm(q.data);
      setForm(f);
      setSaved(f);
    }
  }, [q.data, form]);

  const dirty = useMemo(() => !!form && !!saved && JSON.stringify(form) !== JSON.stringify(saved), [form, saved]);
  const set = <K extends keyof Form>(k: K, v: Form[K]) => setForm((f) => (f ? { ...f, [k]: v } : f));

  const doSave = async (): Promise<boolean> => {
    if (!form) return false;
    setErr(null);
    try {
      const d = await save.mutateAsync(toBody(saved ? onlyActive(form, saved) : form));
      const f = toForm(d);
      setForm(f);
      setSaved(f);
      return true;
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
      return false;
    }
  };

  const doTest = async () => {
    setTestResult(null);
    if (dirty && !(await doSave())) return;
    try {
      setTestResult(await test.mutateAsync());
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  const d = q.data;
  return (
    <ScreenShell>
      <TopBar />
      <div className="mz-scroll" style={{ flex: 1, padding: 28, display: "flex", flexDirection: "column", gap: 20, overflow: "auto" }}>
        <div>
          <div className="mz-eyebrow">Settings</div>
          <div style={{ fontFamily: "var(--f-display)", fontSize: 38, fontWeight: 500, letterSpacing: "-0.025em", marginTop: 4 }}>
            Language model
          </div>
          <div style={{ color: "var(--text-3)", marginTop: 4, fontSize: 13, maxWidth: 680 }}>
            Which model Mazda uses to analyse components, write functions, plan runs and fix round trips. These
            settings apply to the whole installation. An empty field uses the value from <code>.env</code>, shown
            greyed out.
          </div>
        </div>

        {q.isLoading && <Pill>Loading…</Pill>}
        {q.error && <Pill tone="err">Could not load the settings.</Pill>}

        {d && form && (
          <div className="mz-glass" style={{ padding: 22, borderRadius: 16, display: "flex", flexDirection: "column", gap: 18, maxWidth: 820 }}>
            <div role="radiogroup" aria-label="Provider" style={{ display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(260px, 1fr))", gap: 12 }}>
              <ProviderCard
                checked={form.provider === "claude-code"}
                onSelect={() => set("provider", "claude-code")}
                title="Claude Code on this computer"
                text="Uses your own Claude Code login (subscription). No API key: a small bridge on your computer runs claude for Mazda."
              />
              <ProviderCard
                checked={form.provider === "codex"}
                onSelect={() => set("provider", "codex")}
                title="Codex on this computer"
                text="Uses your own Codex login (ChatGPT subscription). No API key: the same bridge runs codex for Mazda."
              />
              <ProviderCard
                checked={form.provider === "openai"}
                onSelect={() => set("provider", "openai")}
                title="API key (OpenAI-compatible)"
                text="Any OpenAI-compatible API: OpenAI, OpenRouter, Ollama, vLLM, DeepSeek, …"
              />
            </div>

            {form.provider === "codex" ? (
              <>
                <BridgeHelp tokenSet={d.defaults.claudeBridgeTokenSet} cli="Codex" />
                <Field label="Bridge URL" hint="where Mazda reaches the bridge">
                  <input style={inputStyle} value={form.claudeBridgeUrl} placeholder={d.defaults.claudeBridgeUrl}
                    onChange={(e) => set("claudeBridgeUrl", e.target.value)} aria-label="Bridge URL" />
                </Field>
                <TwoModels
                  analyzer={form.codexAnalyzerModel} generator={form.codexGeneratorModel}
                  analyzerDefault="Codex's default" generatorDefault="Codex's default"
                  hint="the model names Codex accepts (codex -m); empty uses the model Codex is set to"
                  onAnalyzer={(v) => set("codexAnalyzerModel", v)} onGenerator={(v) => set("codexGeneratorModel", v)}
                />
                <AutoLearnAgent<CodexEffort>
                  cli="Codex"
                  efforts={CODEX_EFFORTS}
                  model={form.codexAgentModel}
                  modelDefault={form.codexGeneratorModel.trim() || "Codex's default"}
                  effort={form.codexAgentEffort}
                  stopAt={form.codexAgentStopAtFiveHourPercent}
                  onModel={(v) => set("codexAgentModel", v)}
                  onEffort={(v) => set("codexAgentEffort", v)}
                  onStopAt={(v) => set("codexAgentStopAtFiveHourPercent", v)}
                />
              </>
            ) : form.provider === "claude-code" ? (
              <>
                <BridgeHelp tokenSet={d.defaults.claudeBridgeTokenSet} cli="Claude Code" />
                <Field label="Bridge URL" hint="where Mazda reaches the bridge">
                  <input style={inputStyle} value={form.claudeBridgeUrl} placeholder={d.defaults.claudeBridgeUrl}
                    onChange={(e) => set("claudeBridgeUrl", e.target.value)} aria-label="Bridge URL" />
                </Field>
                <TwoModels
                  analyzer={form.claudeAnalyzerModel} generator={form.claudeGeneratorModel}
                  analyzerDefault={d.defaults.claudeAnalyzerModel} generatorDefault={d.defaults.claudeGeneratorModel}
                  hint="sonnet, opus, haiku or a full model id"
                  onAnalyzer={(v) => set("claudeAnalyzerModel", v)} onGenerator={(v) => set("claudeGeneratorModel", v)}
                />
                <AutoLearnAgent<ClaudeEffort>
                  cli="Claude Code"
                  efforts={CLAUDE_EFFORTS}
                  model={form.claudeAgentModel}
                  modelDefault={form.claudeGeneratorModel.trim() || d.defaults.claudeGeneratorModel}
                  effort={form.claudeAgentEffort}
                  stopAt={form.claudeAgentStopAtFiveHourPercent}
                  onModel={(v) => set("claudeAgentModel", v)}
                  onEffort={(v) => set("claudeAgentEffort", v)}
                  onStopAt={(v) => set("claudeAgentStopAtFiveHourPercent", v)}
                />
              </>
            ) : (
              <>
                <Field label="API base URL">
                  <input style={inputStyle} value={form.openAiBaseUrl} placeholder={d.defaults.openAiBaseUrl}
                    onChange={(e) => set("openAiBaseUrl", e.target.value)} aria-label="API base URL" />
                </Field>
                <Field
                  label="API key"
                  hint={form.clearOpenAiApiKey ? "will use the key from .env"
                    : d.openAiApiKeySaved ? "a key is saved; type to replace it"
                    : d.defaults.openAiApiKeySet ? "using the key from .env" : "no key set"}
                >
                  <div style={{ display: "flex", gap: 8, alignItems: "center" }}>
                    <input style={inputStyle} type="password" autoComplete="off" value={form.openAiApiKey}
                      placeholder={d.openAiApiKeySaved ? "••••••••  (saved)" : d.defaults.openAiApiKeySet ? "from .env" : "sk-…"}
                      onChange={(e) => setForm((f) => (f ? { ...f, openAiApiKey: e.target.value, clearOpenAiApiKey: false } : f))}
                      aria-label="API key" />
                    {d.openAiApiKeySaved && !form.clearOpenAiApiKey && (
                      <span style={{ flex: "none", whiteSpace: "nowrap" }}>
                        <BtnGhost onClick={() => setForm((f) => (f ? { ...f, openAiApiKey: "", clearOpenAiApiKey: true } : f))}>
                          Forget saved key
                        </BtnGhost>
                      </span>
                    )}
                  </div>
                </Field>
                <TwoModels
                  analyzer={form.openAiAnalyzerModel} generator={form.openAiGeneratorModel}
                  analyzerDefault={d.defaults.openAiAnalyzerModel} generatorDefault={d.defaults.openAiGeneratorModel}
                  hint="the provider's model names"
                  onAnalyzer={(v) => set("openAiAnalyzerModel", v)} onGenerator={(v) => set("openAiGeneratorModel", v)}
                />
              </>
            )}

            <Field label="Timeout per call (seconds)">
              <input style={{ ...inputStyle, maxWidth: 160 }} inputMode="numeric" value={form.timeoutSeconds}
                placeholder={String(d.defaults.timeoutSeconds)}
                onChange={(e) => set("timeoutSeconds", e.target.value.replace(/[^0-9]/g, ""))} aria-label="Timeout per call" />
            </Field>

            <div style={{ display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
              <BtnPrimary onClick={() => void doSave()} disabled={!dirty || save.isPending}>
                {save.isPending ? "Saving…" : dirty ? "Save" : "Saved"}
              </BtnPrimary>
              <BtnGhost onClick={() => void doTest()} disabled={test.isPending || save.isPending}>
                {test.isPending ? "Testing…" : dirty ? "Save and test" : "Test connection"}
              </BtnGhost>
              <span style={{ fontSize: 12, color: "var(--text-3)" }}>
                In use: {providerName(d.effective.provider)} · {d.effective.analyzerModel || "default"} / {d.effective.generatorModel || "default"}
              </span>
            </div>

            {!d.effective.ready && !dirty && <Pill tone="warn">{d.effective.notReadyReason}</Pill>}
            {err && <Pill tone="err">{err}</Pill>}
            {testResult && (
              testResult.ok
                ? <Pill tone="ok">{`Connected: ${testResult.model} answered “${(testResult.reply ?? "").slice(0, 40)}” in ${(testResult.ms / 1000).toFixed(1)} s`}</Pill>
                : <Pill tone="err">{testResult.error}</Pill>
            )}
          </div>
        )}

        {d && saved && (
          <PricesCard
            key={JSON.stringify(d.prices)}
            prices={d.prices}
            customized={d.pricesCustomized}
            onSave={async (prices) => { await save.mutateAsync({ ...toBody(saved), prices }); }}
            onReset={async () => { await save.mutateAsync({ ...toBody(saved), resetPrices: true }); }}
          />
        )}
      </div>
    </ScreenShell>
  );
}

// ── Prices ───────────────────────────────────────────────────────────

/** One editable row: text while typing, parsed on save. */
interface PriceRow { model: string; input: string; cached: string; write: string; output: string }

const toRow = (p: LlmPrice): PriceRow => ({
  model: p.model,
  input: String(p.inputPerM),
  cached: p.cachedInputPerM === null ? "" : String(p.cachedInputPerM),
  write: p.cacheWritePerM === null ? "" : String(p.cacheWritePerM),
  output: String(p.outputPerM),
});

/** Parses the rows; returns the problem instead when one is wrong. */
function parseRows(rows: PriceRow[]): LlmPrice[] | string {
  const out: LlmPrice[] = [];
  const seen = new Set<string>();
  for (const [i, r] of rows.entries()) {
    const model = r.model.trim();
    if (!model) return `Row ${i + 1} needs a model name.`;
    if (seen.has(model.toLowerCase())) return `${model} is listed twice.`;
    seen.add(model.toLowerCase());
    const num = (v: string, optional: boolean): number | null | undefined => {
      if (v.trim() === "") return optional ? null : undefined;
      const n = Number(v);
      return Number.isFinite(n) && n >= 0 ? n : undefined;
    };
    const input = num(r.input, false);
    const output = num(r.output, false);
    const cached = num(r.cached, true);
    const write = num(r.write, true);
    if (input == null || output == null || cached === undefined || write === undefined)
      return `${model}: prices must be numbers of 0 or more (input and output are required).`;
    out.push({ model, inputPerM: input, cachedInputPerM: cached, cacheWritePerM: write, outputPerM: output });
  }
  return out;
}

function PricesCard({ prices, customized, onSave, onReset }: {
  prices: LlmPrice[];
  customized: boolean;
  onSave: (p: LlmPrice[]) => Promise<void>;
  onReset: () => Promise<void>;
}) {
  const [rows, setRows] = useState<PriceRow[]>(() => prices.map(toRow));
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState<string | null>(null);
  const dirty = JSON.stringify(rows) !== JSON.stringify(prices.map(toRow));
  const setCell = (i: number, k: keyof PriceRow, v: string) =>
    setRows((rs) => rs.map((r, j) => (j === i ? { ...r, [k]: k === "model" ? v : v.replace(/[^0-9.]/g, "") } : r)));

  const run = async (work: () => Promise<void>) => {
    setErr(null);
    setBusy(true);
    try { await work(); } catch (e) { setErr(e instanceof ApiError ? e.message : String(e)); } finally { setBusy(false); }
  };
  const save = () => {
    const parsed = parseRows(rows);
    if (typeof parsed === "string") { setErr(parsed); return; }
    void run(() => onSave(parsed));
  };

  return (
    <section className="mz-glass" aria-label="Prices" style={{ padding: 22, borderRadius: 16, display: "flex", flexDirection: "column", gap: 14, maxWidth: 820 }}>
      <div>
        <div style={{ fontSize: 15, fontWeight: 500 }}>Prices</div>
        <div style={{ color: "var(--text-3)", marginTop: 4, fontSize: 12.5, lineHeight: 1.55 }}>
          US dollars per 1 million tokens, used to estimate what API-key calls cost on the Usage page. A model
          matches its exact name or a dated snapshot of it (<code>gpt-4o-2024-08-06</code> uses <code>gpt-4o</code>).
          An empty cached or cache-write price uses the input price. Claude Code and OpenRouter report each call's
          cost themselves, so these prices are not used for them; Claude Code's is the API list price, and on a
          subscription you are not billed per token. Editing prices does not change calls already recorded.
          {!customized && " These are the built-in prices (OpenAI's standard rates)."}
        </div>
      </div>
      <div className="mz-scroll" style={{ overflowX: "auto" }}>
        <table style={{ width: "100%", borderCollapse: "collapse", fontSize: 12.5 }}>
          <thead>
            <tr>
              {["Model", "Input", "Cached input", "Cache write", "Output", ""].map((h) => (
                <th key={h} style={{ textAlign: "left", padding: "4px 6px", fontFamily: "var(--f-mono)", fontSize: 10.5, fontWeight: 400,
                  letterSpacing: "0.06em", textTransform: "uppercase", color: "var(--text-3)", whiteSpace: "nowrap" }}>{h}</th>
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.map((r, i) => (
              <tr key={i}>
                <td style={{ padding: "3px 6px", minWidth: 160 }}>
                  <input style={cellInput} value={r.model} aria-label={`Model, row ${i + 1}`} onChange={(e) => setCell(i, "model", e.target.value)} />
                </td>
                {(["input", "cached", "write", "output"] as const).map((k) => (
                  <td key={k} style={{ padding: "3px 6px", width: 104 }}>
                    <input style={{ ...cellInput, textAlign: "right", fontFamily: "var(--f-mono)" }} inputMode="decimal" value={r[k]}
                      placeholder={k === "cached" || k === "write" ? "= input" : ""}
                      aria-label={`${{ input: "Input", cached: "Cached input", write: "Cache write", output: "Output" }[k]} price, row ${i + 1}`}
                      onChange={(e) => setCell(i, k, e.target.value)} />
                  </td>
                ))}
                <td style={{ padding: "3px 6px", width: 1 }}>
                  <button type="button" aria-label={`Remove ${r.model || `row ${i + 1}`}`} onClick={() => setRows((rs) => rs.filter((_, j) => j !== i))}
                    style={{ background: "none", border: "none", color: "var(--text-3)", cursor: "pointer", fontSize: 15, padding: "2px 6px" }}>×</button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <div style={{ display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
        <BtnGhost onClick={() => setRows((rs) => [...rs, { model: "", input: "", cached: "", write: "", output: "" }])}>Add a model</BtnGhost>
        <BtnPrimary onClick={save} disabled={!dirty || busy}>{busy ? "Saving…" : dirty ? "Save prices" : "Prices saved"}</BtnPrimary>
        {customized && <BtnGhost onClick={() => void run(onReset)} disabled={busy}>Reset to built-in prices</BtnGhost>}
      </div>
      {err && <Pill tone="err">{err}</Pill>}
    </section>
  );
}

const cellInput: CSSProperties = {
  width: "100%",
  padding: "6px 8px",
  background: "var(--glass-1)",
  border: "1px solid var(--glass-stroke-2)",
  borderRadius: 6,
  color: "var(--text-1)",
  fontSize: 12.5,
  outline: "none",
};

function ProviderCard({ checked, onSelect, title, text }: { checked: boolean; onSelect: () => void; title: string; text: string }) {
  const descId = useId();
  return (
    <button
      type="button"
      role="radio"
      aria-checked={checked}
      aria-label={title}
      aria-describedby={descId}
      onClick={onSelect}
      style={{
        textAlign: "left",
        padding: 14,
        borderRadius: 12,
        cursor: "pointer",
        background: checked ? "rgba(234,88,12,0.12)" : "var(--glass-1)",
        border: `1px solid ${checked ? "rgba(234,88,12,0.6)" : "var(--glass-stroke-2)"}`,
        color: "var(--text-1)",
        display: "flex",
        gap: 10,
        alignItems: "flex-start",
      }}
    >
      <span
        aria-hidden
        style={{
          marginTop: 2, width: 14, height: 14, borderRadius: 999, flex: "none",
          border: `2px solid ${checked ? "#ea580c" : "var(--text-4)"}`,
          background: checked ? "radial-gradient(#ea580c 0 40%, transparent 45%)" : "transparent",
        }}
      />
      <span style={{ display: "flex", flexDirection: "column", gap: 4 }}>
        <span style={{ fontSize: 14, fontWeight: 500 }}>{title}</span>
        <span id={descId} style={{ fontSize: 12, color: "var(--text-3)", lineHeight: 1.45 }}>{text}</span>
      </span>
    </button>
  );
}

function BridgeHelp({ tokenSet, cli }: { tokenSet: boolean; cli: string }) {
  return (
    <div style={{ fontSize: 12.5, color: "var(--text-2)", lineHeight: 1.6, background: "var(--glass-1)", border: "1px solid var(--glass-stroke)", borderRadius: 10, padding: "10px 14px" }}>
      Install {cli} and sign in on your computer, then start the bridge there and keep it running:
      <pre style={codeStyle}>node tools/claude-bridge/bridge.mjs</pre>
      {tokenSet ? (
        <span style={{ color: "var(--text-3)" }}>The bridge token is set in <code>.env</code>.</span>
      ) : (
        <>
          <span style={{ color: "#f0a89e" }}>The bridge token is not set.</span> Create it in the repository folder, then restart the API:
          <pre style={codeStyle}>{`echo "CLAUDE_BRIDGE_TOKEN=$(node -e "console.log(require('crypto').randomBytes(32).toString('hex'))")" >> .env
docker compose up -d api`}</pre>
        </>
      )}
    </div>
  );
}

function TwoModels(p: {
  analyzer: string; generator: string; analyzerDefault: string; generatorDefault: string; hint: string;
  onAnalyzer: (v: string) => void; onGenerator: (v: string) => void;
}) {
  return (
    <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(240px, 1fr))", gap: 12, alignItems: "end" }}>
      <Field label="Analyzer model" hint="analysis">
        <input style={inputStyle} value={p.analyzer} placeholder={p.analyzerDefault} onChange={(e) => p.onAnalyzer(e.target.value)} aria-label="Analyzer model" />
      </Field>
      <Field label="Generator model" hint="code, plans, fixes">
        <input style={inputStyle} value={p.generator} placeholder={p.generatorDefault} onChange={(e) => p.onGenerator(e.target.value)} aria-label="Generator model" />
      </Field>
      <div style={{ gridColumn: "1 / -1", fontSize: 11.5, color: "var(--text-4)", marginTop: -6 }}>Model names: {p.hint}.</div>
    </div>
  );
}

function AutoLearnAgent<E extends string>(p: {
  cli: string; efforts: E[];
  model: string; modelDefault: string; effort: "" | E; stopAt: string;
  onModel: (v: string) => void; onEffort: (v: "" | E) => void; onStopAt: (v: string) => void;
}) {
  const pct = Number(p.stopAt);
  const badPct = p.stopAt !== "" && (!Number.isFinite(pct) || pct < 1 || pct > 100);
  return (
    <section aria-label="Learning automatically" style={{ display: "flex", flexDirection: "column", gap: 12, borderTop: "1px solid var(--glass-stroke)", paddingTop: 16 }}>
      <div>
        <div style={{ fontSize: 14, fontWeight: 500 }}>Learning automatically</div>
        <div style={{ color: "var(--text-3)", marginTop: 4, fontSize: 12, lineHeight: 1.5 }}>
          How {p.cli} explores the app when it learns on its own. Empty fields use the defaults.
        </div>
      </div>
      <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(200px, 1fr))", gap: 12, alignItems: "end" }}>
        <Field label="Model" hint="explores the app">
          <input style={inputStyle} value={p.model} placeholder={p.modelDefault}
            onChange={(e) => p.onModel(e.target.value)} aria-label="Learning automatically model" />
        </Field>
        <Field label="Effort">
          <Select<"default" | E>
            value={p.effort || "default"}
            options={[
              { value: "default" as const, label: `${p.cli}'s default` },
              ...p.efforts.map((x) => ({ value: x, label: x })),
            ]}
            onChange={(v) => p.onEffort(v === "default" ? "" : (v as E))}
            ariaLabel="Learning automatically effort"
          />
        </Field>
        <Field label="Stop at 5-hour usage" hint="%">
          <input style={inputStyle} inputMode="numeric" value={p.stopAt} placeholder="never"
            onChange={(e) => p.onStopAt(e.target.value.replace(/[^0-9]/g, "").slice(0, 3))}
            aria-label="Stop at this percentage of the 5-hour limit" aria-invalid={badPct} />
        </Field>
      </div>
      <div style={{ fontSize: 11.5, color: badPct ? "#f0a89e" : "var(--text-4)", marginTop: -4, lineHeight: 1.5 }}>
        {badPct
          ? "Use a percentage from 1 to 100, or leave it empty to never stop."
          : `Exploring stops once your ${p.cli} subscription's 5-hour usage reaches this percentage, and a new run won't start until the window resets. Sections already recorded are still analyzed.`}
      </div>
    </section>
  );
}

function Field({ label, hint, children }: { label: string; hint?: string; children: ReactNode }) {
  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "baseline", gap: 8 }}>
        <span style={{ fontFamily: "var(--f-mono)", fontSize: 10.5, letterSpacing: "0.06em", color: "var(--text-3)", textTransform: "uppercase", whiteSpace: "nowrap" }}>
          {label}
        </span>
        {hint && <span style={{ fontFamily: "var(--f-mono)", fontSize: 10.5, color: "var(--text-4)", textAlign: "right" }}>{hint}</span>}
      </div>
      {children}
    </div>
  );
}

const inputStyle: CSSProperties = {
  width: "100%",
  padding: "10px 12px",
  background: "var(--glass-1)",
  border: "1px solid var(--glass-stroke-2)",
  borderRadius: 8,
  color: "var(--text-1)",
  fontFamily: "var(--f-sans)",
  fontSize: 13,
  outline: "none",
};

const codeStyle: CSSProperties = {
  margin: "6px 0",
  padding: "8px 10px",
  background: "rgba(0,0,0,0.35)",
  borderRadius: 8,
  fontFamily: "var(--f-mono)",
  fontSize: 12,
  whiteSpace: "pre-wrap",
  wordBreak: "break-all",
  color: "var(--text-1)",
};
