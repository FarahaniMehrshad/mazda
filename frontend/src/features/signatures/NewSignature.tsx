import { useState } from "react";
import { useNavigate, useSearchParams } from "react-router-dom";
import { TopBar } from "@/shared/components/TopBar";
import { ScreenShell, BtnPrimary, BtnGhost, Pill } from "@/shared/components/Primitives";
import { ApiError } from "@/shared/api/client";
import type { SignatureMode } from "@/shared/api/types";
import { Field, inputStyle } from "@/features/recordings/LearnPage";
import { useSaveSignature, useUpdateSignatureDescription } from "./api";

const MAX_NAME_CHARS = 80;
const MAX_DESCRIPTION_CHARS = 50_000;

/** The workspace a new signature goes in (`?workspace=<id>`), or null for the top of the shelf. */
export function useNewSignatureWorkspace(): string | null {
  const [params] = useSearchParams();
  return params.get("workspace") || null;
}

/** The first thing a new signature asks: how the author wants to work. */
export function ModeChooser({ onPick }: { onPick: (mode: SignatureMode) => void }) {
  const navigate = useNavigate();
  return (
    <ScreenShell>
      <TopBar crumb="new signature" />
      <div className="mz-scroll" style={{ flex: 1, overflow: "auto" }}>
        <div style={{ padding: "48px 40px 80px", maxWidth: 920, margin: "0 auto" }}>
          <div className="mz-eyebrow">NEW SIGNATURE</div>
          <div style={{ fontSize: 24, fontWeight: 500, marginTop: 8 }}>How do you want to build it?</div>
          <div style={{ fontSize: 13, color: "var(--text-3)", marginTop: 8, lineHeight: 1.5, maxWidth: 640 }}>
            A signature teaches Mazda one app so it can act on it for you. You can switch between the two ways
            later; nothing is lost.
          </div>

          <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 20, marginTop: 28 }}>
            <ModeCard
              title="AutoPilot"
              badge="Recommended"
              lines={[
                "Show Mazda how you use your app, or let it try the app by itself.",
                "Mazda learns from each recording and builds the actions on its own.",
                "It checks every action on the page and fixes what does not work.",
                "Then just say what you want done.",
              ]}
              cta="Use AutoPilot"
              primary
              onClick={() => onPick("AutoPilot")}
            />
            <ModeCard
              title="Manual"
              badge="For developers"
              lines={[
                "Start from your component's source code, or from recordings.",
                "Review every step: elements, relationships, user flows.",
                "Edit and test each function's code, with logs, JSON and traces.",
              ]}
              cta="Use Manual"
              onClick={() => onPick("Manual")}
            />
          </div>

          <div style={{ marginTop: 24 }}>
            <BtnGhost onClick={() => navigate(-1)}>Cancel</BtnGhost>
          </div>
        </div>
      </div>
    </ScreenShell>
  );
}

function ModeCard({
  title,
  badge,
  lines,
  cta,
  primary,
  onClick,
}: {
  title: string;
  badge: string;
  lines: string[];
  cta: string;
  primary?: boolean;
  onClick: () => void;
}) {
  return (
    <div
      className="mz-glass"
      style={{
        padding: 22,
        display: "flex",
        flexDirection: "column",
        gap: 14,
        border: primary ? "1px solid rgba(234,112,40,0.45)" : undefined,
      }}
    >
      <div style={{ display: "flex", alignItems: "center", gap: 10 }}>
        <div style={{ fontSize: 18, fontWeight: 500 }}>{title}</div>
        <Pill tone={primary ? "orange" : "neutral"}>{badge}</Pill>
      </div>
      <ul style={{ margin: 0, paddingLeft: 18, display: "flex", flexDirection: "column", gap: 6 }}>
        {lines.map((l) => (
          <li key={l} style={{ fontSize: 13, color: "var(--text-2)", lineHeight: 1.5 }}>
            {l}
          </li>
        ))}
      </ul>
      <div style={{ marginTop: "auto" }}>
        {primary ? <BtnPrimary onClick={onClick}>{cta}</BtnPrimary> : <BtnGhost onClick={onClick}>{cta}</BtnGhost>}
      </div>
    </div>
  );
}

/** AutoPilot needs only a name and, if the author likes, what the app is for. */
export function AutoPilotCreate({ onBack }: { onBack: () => void }) {
  const navigate = useNavigate();
  const workspaceId = useNewSignatureWorkspace();
  const save = useSaveSignature();
  const updateDescription = useUpdateSignatureDescription();
  const [name, setName] = useState("");
  const [description, setDescription] = useState("");
  const [err, setErr] = useState<string | null>(null);
  const busy = save.isPending || updateDescription.isPending;

  const onCreate = async () => {
    setErr(null);
    const trimmed = name.trim();
    if (!trimmed) return setErr("Give it a name first.");
    if (trimmed.length > MAX_NAME_CHARS) return setErr(`The name is too long (at most ${MAX_NAME_CHARS} characters).`);
    if (description.length > MAX_DESCRIPTION_CHARS) return setErr("The description is too long.");
    try {
      const sig = await save.mutateAsync({ name: trimmed, source: "recorded", type: "component", elements: [], mode: "AutoPilot", workspaceId });
      if (description.trim()) await updateDescription.mutateAsync({ id: sig.id, description: description.trim() });
      navigate(`/signatures/${sig.id}/learn`);
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : "Could not create it.");
    }
  };

  return (
    <ScreenShell>
      <TopBar crumb="new signature · AutoPilot" />
      <div className="mz-scroll" style={{ flex: 1, overflow: "auto" }}>
        <div style={{ padding: "48px 40px 80px", maxWidth: 640, margin: "0 auto" }}>
          <div className="mz-eyebrow">AUTOPILOT</div>
          <div style={{ fontSize: 24, fontWeight: 500, marginTop: 8 }}>What app should Mazda learn?</div>
          <div style={{ fontSize: 13, color: "var(--text-3)", marginTop: 8, lineHeight: 1.5 }}>
            Next, open the app in Chrome and show Mazda how you use it, or let Mazda try it by itself.
          </div>

          <div className="mz-glass" style={{ padding: 22, marginTop: 24, display: "flex", flexDirection: "column", gap: 16 }}>
            <Field label="Name">
              <input
                value={name}
                onChange={(e) => setName(e.target.value)}
                placeholder="e.g. Sales dashboards"
                style={{ ...inputStyle, fontFamily: "var(--f-sans)", fontSize: 14 }}
                autoFocus
              />
            </Field>
            <Field
              label="What does it do? (optional)"
              hint="In your own words: what the app is for, and anything Mazda should know, such as what a field means."
            >
              <textarea
                value={description}
                onChange={(e) => setDescription(e.target.value)}
                rows={5}
                placeholder="e.g. Our reporting tool: each dashboard holds charts built from the Orders data."
                style={{ ...inputStyle, fontFamily: "var(--f-sans)", fontSize: 13, resize: "vertical" }}
              />
            </Field>
            {err && <Pill tone="err">{err}</Pill>}
            <div style={{ display: "flex", gap: 10, justifyContent: "space-between" }}>
              <BtnGhost onClick={onBack}>← Back</BtnGhost>
              <BtnPrimary onClick={onCreate} disabled={busy || !name.trim()}>
                {busy ? "Creating…" : "Create and start learning →"}
              </BtnPrimary>
            </div>
          </div>
        </div>
      </div>
    </ScreenShell>
  );
}
