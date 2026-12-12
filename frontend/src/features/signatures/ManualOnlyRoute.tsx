import type { ReactNode } from "react";
import { Navigate, useParams } from "react-router-dom";
import { isAutoPilot, useSignature } from "./api";

/**
 * Elements, informational, relationships and user flows are Manual-mode pages:
 * an AutoPilot signature is sent to Learn instead. Switch to Manual (the
 * "Show advanced" button) to open them; nothing on them is lost meanwhile.
 */
export function ManualOnlyRoute({ children }: { children: ReactNode }) {
  const { id } = useParams<{ id: string }>();
  const sig = useSignature(id);
  if (isAutoPilot(sig.data)) return <Navigate to={`/signatures/${id}/learn`} replace />;
  return <>{children}</>;
}
