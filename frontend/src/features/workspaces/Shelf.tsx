import { useState, type ReactNode } from "react";
import { useNavigate } from "react-router-dom";
import { BtnGhost, BtnPrimary, Pill } from "@/shared/components/Primitives";
import { Select } from "@/shared/components/Select";
import { Icon } from "@/shared/icons/Icon";
import { ApiError } from "@/shared/api/client";
import type { WorkspaceDto } from "@/shared/api/types";
import { Field, inputStyle } from "@/features/recordings/LearnPage";
import { TOP, moveTargets, useCreateWorkspace, useWorkspaces } from "./api";

/** A workspace on the shelf: click to open it. */
export function WorkspaceCard({ ws, all, footer }: { ws: WorkspaceDto; all: WorkspaceDto[]; footer?: ReactNode }) {
  const navigate = useNavigate();
  const children = all.filter((w) => w.parentId === ws.id).length;
  return (
    <div
      className="mz-glass mz-fade-in"
      style={{ padding: 18, display: "flex", flexDirection: "column", gap: 12, cursor: "pointer" }}
      onClick={() => navigate(`/workspaces/${ws.id}`)}
    >
      <div style={{ display: "flex", alignItems: "center", gap: 12 }}>
        <div
          style={{
            width: 38,
            height: 38,
            borderRadius: 10,
            background: "linear-gradient(135deg, rgba(80,120,200,0.22), rgba(40,60,120,0.4))",
            border: "1px solid rgba(120,160,240,0.4)",
            display: "grid",
            placeItems: "center",
            color: "var(--text-1)",
          }}
        >
          {Icon.folder(18)}
        </div>
        <div style={{ minWidth: 0 }}>
          <div style={{ fontWeight: 500, fontSize: 14, color: "var(--text-1)" }}>{ws.name}</div>
          <div style={{ fontSize: 11, color: "var(--text-3)", fontFamily: "var(--f-mono)" }}>workspace</div>
        </div>
      </div>
      {ws.description && (
        <div
          style={{
            fontSize: 12,
            color: "var(--text-3)",
            lineHeight: 1.45,
            display: "-webkit-box",
            WebkitLineClamp: 2,
            WebkitBoxOrient: "vertical",
            overflow: "hidden",
          }}
        >
          {ws.description}
        </div>
      )}
      <div className="mz-divider" />
      <div style={{ display: "flex", gap: 6, flexWrap: "wrap", alignItems: "center" }}>
        <Pill tone="orange" icon={Icon.code(10)}>
          {ws.signatureCount} signature{ws.signatureCount === 1 ? "" : "s"}
        </Pill>
        {children > 0 && <Pill icon={Icon.folder(10)}>{children} workspace{children === 1 ? "" : "s"}</Pill>}
        <Pill>{ws.functionCount} functions</Pill>
      </div>
      {footer}
    </div>
  );
}

/**
 * "Move to…" picker for a card. Stops clicks from reaching the card (React
 * events bubble out of the picker's portal through the component tree).
 */
export function MoveTo({
  current,
  exclude,
  onMove,
  busy,
}: {
  current: string | null;
  exclude?: Set<string>;
  onMove: (workspaceId: string | null) => void;
  busy?: boolean;
}) {
  const { data: all } = useWorkspaces();
  return (
    <div onClick={(e) => e.stopPropagation()} style={{ display: "flex", alignItems: "center", gap: 8 }}>
      <span style={{ fontSize: 11, color: "var(--text-4)", whiteSpace: "nowrap" }}>Move to</span>
      <Select
        value={current ?? TOP}
        options={moveTargets(all, exclude)}
        onChange={(v) => {
          const next = v === TOP ? null : v;
          if (next !== current) onMove(next);
        }}
        disabled={busy}
        ariaLabel="Move to workspace"
        style={{ flex: 1, minWidth: 0 }}
      />
    </div>
  );
}

/** Inline form to make a workspace under `parentId` (or at the top). */
export function NewWorkspaceForm({ parentId, onDone }: { parentId: string | null; onDone: () => void }) {
  const create = useCreateWorkspace();
  const navigate = useNavigate();
  const [name, setName] = useState("");
  const [description, setDescription] = useState("");
  const [err, setErr] = useState<string | null>(null);

  const submit = async () => {
    setErr(null);
    if (!name.trim()) return setErr("Give it a name first.");
    try {
      const ws = await create.mutateAsync({ name: name.trim(), description: description.trim() || undefined, parentId });
      onDone();
      navigate(`/workspaces/${ws.id}`);
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : "Could not create it.");
    }
  };

  return (
    <div className="mz-glass" style={{ padding: 20, display: "flex", flexDirection: "column", gap: 14, maxWidth: 640 }}>
      <div className="mz-eyebrow">New workspace</div>
      <Field label="Name">
        <input
          value={name}
          onChange={(e) => setName(e.target.value)}
          placeholder="e.g. Sales"
          style={{ ...inputStyle, fontFamily: "var(--f-sans)", fontSize: 14 }}
          autoFocus
          onKeyDown={(e) => e.key === "Enter" && submit()}
        />
      </Field>
      <Field
        label="What is this part of the app for? (optional)"
        hint="Mazda reads this when it decides which parts of the app a request needs."
      >
        <textarea
          value={description}
          onChange={(e) => setDescription(e.target.value)}
          rows={3}
          placeholder="e.g. Customers and their orders: add customers, place orders, change an order's status."
          style={{ ...inputStyle, fontFamily: "var(--f-sans)", fontSize: 13, resize: "vertical" }}
        />
      </Field>
      {err && <Pill tone="err">{err}</Pill>}
      <div style={{ display: "flex", gap: 10 }}>
        <BtnPrimary onClick={submit} disabled={create.isPending || !name.trim()}>
          {create.isPending ? "Creating…" : "Create workspace"}
        </BtnPrimary>
        <BtnGhost onClick={onDone}>Cancel</BtnGhost>
      </div>
    </div>
  );
}

/** A titled grid of cards. */
export function CardGrid({ title, children }: { title: string; children: ReactNode }) {
  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 10 }}>
      <div className="mz-eyebrow">{title}</div>
      <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fill, minmax(320px, 1fr))", gap: 16 }}>
        {children}
      </div>
    </div>
  );
}
