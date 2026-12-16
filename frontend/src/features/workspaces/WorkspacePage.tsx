import { useEffect, useState } from "react";
import { useNavigate, useParams } from "react-router-dom";
import { TopBar } from "@/shared/components/TopBar";
import { BtnGhost, BtnPrimary, Pill, ScreenShell } from "@/shared/components/Primitives";
import { Icon } from "@/shared/icons/Icon";
import { ApiError } from "@/shared/api/client";
import type { WorkspaceCatalogueDto } from "@/shared/api/types";
import { Field, inputStyle } from "@/features/recordings/LearnPage";
import { useSignatures } from "@/features/signatures/api";
import { EmptyHint, SignatureCard } from "@/features/signatures/LibraryPage";
import {
  pathTo,
  subtreeIds,
  useDeleteWorkspace,
  useMoveWorkspace,
  useUpdateWorkspace,
  useWorkspaceCatalogue,
  useWorkspaces,
} from "./api";
import { CardGrid, MoveTo, NewWorkspaceForm, WorkspaceCard } from "./Shelf";

/**
 * One workspace: its own signatures, its child workspaces, and every
 * function a run of it can use. "Run this workspace" plans over all of them;
 * Mazda first picks the sections a request needs.
 */
export function WorkspacePage() {
  const { id } = useParams<{ id: string }>();
  const navigate = useNavigate();
  const { data: all, isLoading } = useWorkspaces();
  const { data: signatures } = useSignatures();
  const del = useDeleteWorkspace();
  const move = useMoveWorkspace();
  const [creating, setCreating] = useState(false);
  const [editing, setEditing] = useState(false);
  const [showCatalogue, setShowCatalogue] = useState(false);

  const ws = all?.find((w) => w.id === id);
  const path = pathTo(all, id);
  const children = (all ?? []).filter((w) => w.parentId === id);
  const own = (signatures ?? []).filter((s) => s.workspaceId === id);

  if (!isLoading && all && !ws) {
    return (
      <ScreenShell>
        <TopBar crumb="workspace" />
        <div style={{ padding: 28 }}>
          <EmptyHint text="This workspace no longer exists." cta={<BtnGhost onClick={() => navigate("/signatures")}>Back to the shelf</BtnGhost>} />
        </div>
      </ScreenShell>
    );
  }

  const onDelete = async () => {
    if (!ws) return;
    const where = ws.parentId ? `"${all?.find((w) => w.id === ws.parentId)?.name}"` : "the top of the shelf";
    if (!confirm(`Delete the workspace "${ws.name}"? Its signatures and workspaces move to ${where}; nothing in them is deleted.`)) return;
    try {
      await del.mutateAsync(ws.id);
      navigate(ws.parentId ? `/workspaces/${ws.parentId}` : "/signatures");
    } catch (e) {
      alert(e instanceof ApiError ? e.message : "Could not delete it.");
    }
  };

  return (
    <ScreenShell>
      <TopBar crumb={ws ? `workspace · ${ws.name}` : "workspace"} />
      <div className="mz-scroll" style={{ flex: 1, padding: 28, display: "flex", flexDirection: "column", gap: 20, overflow: "auto" }}>
        {/* ── Breadcrumb ── */}
        <div style={{ display: "flex", gap: 6, alignItems: "center", fontSize: 12, color: "var(--text-3)", flexWrap: "wrap" }}>
          <Crumb onClick={() => navigate("/signatures")}>Shelf</Crumb>
          {path.map((w) => (
            <span key={w.id} style={{ display: "contents" }}>
              <span style={{ color: "var(--text-4)" }}>/</span>
              {w.id === id ? (
                <span style={{ color: "var(--text-1)" }}>{w.name}</span>
              ) : (
                <Crumb onClick={() => navigate(`/workspaces/${w.id}`)}>{w.name}</Crumb>
              )}
            </span>
          ))}
        </div>

        {/* ── Header ── */}
        {ws && !editing && (
          <div style={{ display: "flex", alignItems: "flex-end", justifyContent: "space-between", gap: 20, flexWrap: "wrap" }}>
            <div style={{ minWidth: 0, maxWidth: 760 }}>
              <div className="mz-eyebrow">Workspace</div>
              <div style={{ fontFamily: "var(--f-display)", fontSize: 38, fontWeight: 500, letterSpacing: "-0.025em", marginTop: 4 }}>
                {ws.name}
              </div>
              <div style={{ color: ws.description ? "var(--text-2)" : "var(--text-4)", marginTop: 6, fontSize: 13, lineHeight: 1.5, whiteSpace: "pre-wrap" }}>
                {ws.description || "No description yet. Say what this part of the app is for: Mazda reads it when it picks the sections a request needs."}
              </div>
            </div>
            <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
              <BtnGhost onClick={() => setEditing(true)}>Edit</BtnGhost>
              <BtnGhost icon={Icon.folder()} onClick={() => setCreating(true)}>
                New workspace
              </BtnGhost>
              <BtnGhost icon={Icon.plus()} onClick={() => navigate(`/signatures/new?workspace=${ws.id}`)}>
                New signature here
              </BtnGhost>
              <BtnPrimary icon={Icon.play()} onClick={() => navigate(`/workspaces/${ws.id}/run`)}>
                Run this workspace
              </BtnPrimary>
            </div>
          </div>
        )}
        {ws && editing && <EditWorkspace id={ws.id} name={ws.name} description={ws.description} onDone={() => setEditing(false)} />}

        {creating && ws && <NewWorkspaceForm parentId={ws.id} onDone={() => setCreating(false)} />}

        {ws && (
          <div style={{ display: "flex", gap: 16, alignItems: "center", flexWrap: "wrap" }}>
            <div style={{ width: 360 }}>
              <MoveTo
                current={ws.parentId}
                exclude={subtreeIds(all, ws.id)}
                busy={move.isPending}
                onMove={(parentId) =>
                  move.mutate({ id: ws.id, parentId }, { onError: (e) => alert(e instanceof ApiError ? e.message : "Could not move it.") })
                }
              />
            </div>
            <BtnGhost onClick={onDelete} disabled={del.isPending}>
              Delete workspace
            </BtnGhost>
          </div>
        )}

        {children.length > 0 && (
          <CardGrid title="Workspaces">
            {children.map((w) => (
              <WorkspaceCard key={w.id} ws={w} all={all ?? []} />
            ))}
          </CardGrid>
        )}

        {own.length > 0 && (
          <CardGrid title="Signatures">
            {own.map((s) => (
              <SignatureCard key={s.id} sig={s} />
            ))}
          </CardGrid>
        )}

        {ws && children.length === 0 && own.length === 0 && (
          <EmptyHint
            text="Nothing here yet. Add a signature for each section of this part of the app, or move existing ones here."
            cta={
              <BtnPrimary icon={Icon.plus()} onClick={() => navigate(`/signatures/new?workspace=${ws.id}`)}>
                New signature here
              </BtnPrimary>
            }
          />
        )}

        {ws && (
          <div className="mz-glass" style={{ padding: 18 }}>
            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
              <div>
                <div className="mz-eyebrow">Catalogue</div>
                <div style={{ fontSize: 12, color: "var(--text-3)", marginTop: 4 }}>
                  Every function a run of this workspace can use, by workspace and signature.
                </div>
              </div>
              <BtnGhost onClick={() => setShowCatalogue((v) => !v)}>{showCatalogue ? "Hide" : "Show"}</BtnGhost>
            </div>
            {showCatalogue && <Catalogue id={ws.id} />}
          </div>
        )}
      </div>
    </ScreenShell>
  );
}

function Crumb({ children, onClick }: { children: React.ReactNode; onClick: () => void }) {
  return (
    <button onClick={onClick} style={{ background: "none", border: "none", padding: 0, color: "var(--text-3)", cursor: "pointer", font: "inherit" }}>
      {children}
    </button>
  );
}

function EditWorkspace({ id, name, description, onDone }: { id: string; name: string; description: string; onDone: () => void }) {
  const update = useUpdateWorkspace();
  const [n, setN] = useState(name);
  const [d, setD] = useState(description);
  const [err, setErr] = useState<string | null>(null);
  useEffect(() => {
    setN(name);
    setD(description);
  }, [name, description]);

  const save = async () => {
    setErr(null);
    if (!n.trim()) return setErr("The name cannot be empty.");
    try {
      await update.mutateAsync({ id, name: n.trim(), description: d.trim() });
      onDone();
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : "Could not save it.");
    }
  };

  return (
    <div className="mz-glass" style={{ padding: 20, display: "flex", flexDirection: "column", gap: 14, maxWidth: 760 }}>
      <Field label="Name">
        <input value={n} onChange={(e) => setN(e.target.value)} style={{ ...inputStyle, fontFamily: "var(--f-sans)", fontSize: 14 }} />
      </Field>
      <Field label="What is this part of the app for?" hint="Mazda reads this when it decides which parts of the app a request needs, and when it plans.">
        <textarea value={d} onChange={(e) => setD(e.target.value)} rows={5} style={{ ...inputStyle, fontFamily: "var(--f-sans)", fontSize: 13, resize: "vertical" }} />
      </Field>
      {err && <Pill tone="err">{err}</Pill>}
      <div style={{ display: "flex", gap: 10 }}>
        <BtnPrimary onClick={save} disabled={update.isPending}>
          {update.isPending ? "Saving…" : "Save"}
        </BtnPrimary>
        <BtnGhost onClick={onDone}>Cancel</BtnGhost>
      </div>
    </div>
  );
}

function Catalogue({ id }: { id: string }) {
  const { data, isLoading, error } = useWorkspaceCatalogue(id);
  if (isLoading) return <div style={{ fontSize: 12, color: "var(--text-3)", marginTop: 12 }}>Loading…</div>;
  if (error) return <div style={{ fontSize: 12, color: "var(--err)", marginTop: 12 }}>{(error as Error).message}</div>;
  if (!data) return null;
  return (
    <div style={{ marginTop: 14 }}>
      <CatalogueNode node={data} depth={0} />
    </div>
  );
}

function CatalogueNode({ node, depth }: { node: WorkspaceCatalogueDto; depth: number }) {
  return (
    <div style={{ marginLeft: depth === 0 ? 0 : 18, borderLeft: depth === 0 ? "none" : "1px solid var(--glass-2, rgba(255,255,255,0.08))", paddingLeft: depth === 0 ? 0 : 12, marginTop: depth === 0 ? 0 : 12 }}>
      <div style={{ display: "flex", alignItems: "center", gap: 8, fontWeight: 500, fontSize: 13 }}>
        {Icon.folder(13)} {node.name}
      </div>
      {node.signatures.map((s) => (
        <div key={s.id} style={{ marginTop: 10, marginLeft: 18 }}>
          <div style={{ display: "flex", alignItems: "center", gap: 8, fontSize: 13, color: "var(--text-1)" }}>
            {Icon.code(12)} {s.name}
            <span style={{ fontSize: 11, color: "var(--text-4)" }}>{s.functions.length} functions</span>
          </div>
          {s.functions.length === 0 && (
            <div style={{ fontSize: 12, color: "var(--text-4)", marginLeft: 20, marginTop: 4 }}>No functions yet: build them on the signature first.</div>
          )}
          {s.functions.map((f) => (
            <div key={f.name} style={{ display: "flex", gap: 8, marginLeft: 20, marginTop: 4, fontSize: 12, lineHeight: 1.45 }}>
              <span style={{ fontFamily: "var(--f-mono)", color: f.kind === "Action" ? "var(--orange-200)" : "var(--text-3)", whiteSpace: "nowrap" }}>
                {f.kind === "Action" ? "does" : "reads"} {f.name}
              </span>
              <span style={{ color: "var(--text-3)" }}>{f.description}</span>
            </div>
          ))}
        </div>
      ))}
      {node.workspaces.map((w) => (
        <CatalogueNode key={w.id} node={w} depth={depth + 1} />
      ))}
    </div>
  );
}
