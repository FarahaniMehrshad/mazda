import { useState } from "react";
import { useNavigate } from "react-router-dom";
import { StepIndicator } from "@/shared/components/Primitives";
import { useStepNavigator, type StepNavigatorContext } from "@/shared/components/useStepNavigator";
import { ApiError } from "@/shared/api/client";
import type { SignatureDto } from "@/shared/api/types";
import { isAutoPilot, useSetSignatureMode } from "./api";

/**
 * The wizard's step bar for a signature's pages, with the AutoPilot / Manual
 * switch beside it. AutoPilot shows four plain steps; Manual shows all eight.
 * Switching changes only what is shown: nothing learned or built is lost.
 */
export function WizardBar({
  sig,
  step,
  ctx,
}: {
  sig: SignatureDto | undefined;
  step: 0 | 2 | 3 | 4 | 5 | 6 | 7 | 8;
  /** Defaults to the signature's own pages; RunPage passes its run. */
  ctx?: StepNavigatorContext | null;
}) {
  const navigator = useStepNavigator(ctx ?? (sig ? { mode: "signature", signatureId: sig.id } : null));
  const auto = isAutoPilot(sig);
  return (
    <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", gap: 16, flexWrap: "wrap" }}>
      <StepIndicator step={step} onStepClick={navigator} autopilot={auto} />
      {sig && <ModeSwitch sig={sig} step={step} />}
    </div>
  );
}

/** "Show everything" in AutoPilot, "Back to AutoPilot" in Manual. */
export function ModeSwitch({ sig, step }: { sig: SignatureDto; step: number }) {
  const setMode = useSetSignatureMode(sig.id);
  const navigate = useNavigate();
  const [err, setErr] = useState<string | null>(null);
  const auto = isAutoPilot(sig);

  const onToggle = async () => {
    setErr(null);
    try {
      await setMode.mutateAsync(auto ? "Manual" : "AutoPilot");
      // The Manual-only pages have no place in AutoPilot.
      if (!auto && step >= 2 && step <= 5) navigate(`/signatures/${sig.id}/learn`);
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  return (
    <div style={{ display: "flex", alignItems: "center", gap: 10, marginLeft: "auto" }}>
      {err && <span style={{ fontSize: 11.5, color: "var(--err)" }}>{err}</span>}
      <span style={{ fontSize: 11.5, color: "var(--text-3)" }}>{auto ? "AutoPilot" : "Manual"}</span>
      <button
        type="button"
        onClick={onToggle}
        disabled={setMode.isPending}
        title={
          auto
            ? "Show every page Mazda has: elements, user flows, function code, logs and traces."
            : "Show only Learn, Functions, Validate and Run, and learn from each recording by itself."
        }
        style={{
          background: "var(--glass-2)",
          border: "1px solid var(--glass-stroke-2)",
          color: "var(--text-2)",
          borderRadius: 999,
          padding: "5px 12px",
          fontSize: 11.5,
          cursor: setMode.isPending ? "wait" : "pointer",
        }}
      >
        {setMode.isPending ? "Switching…" : auto ? "Show advanced (Manual)" : "Switch to AutoPilot"}
      </button>
    </div>
  );
}
