import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { api } from "@/shared/api/client";
import type { WorkspaceCatalogueDto, WorkspaceDto } from "@/shared/api/types";

/**
 * Workspaces: folders of signatures (and of other workspaces), usually one
 * per section of an app. Running a workspace plans over the functions of
 * every signature beneath it.
 */
export const workspaceApi = {
  list: () => api.get<WorkspaceDto[]>("/api/workspaces/"),
  create: (body: { name: string; description?: string; parentId?: string | null }) =>
    api.post<WorkspaceDto>("/api/workspaces/", body),
  update: (id: string, body: { name: string; description?: string }) =>
    api.put<WorkspaceDto>(`/api/workspaces/${id}`, body),
  move: (id: string, parentId: string | null) =>
    api.patch<WorkspaceDto>(`/api/workspaces/${id}/parent`, { parentId }),
  /** Its signatures and child workspaces move up to its parent. */
  remove: (id: string) => api.del<void>(`/api/workspaces/${id}`),
  catalogue: (id: string) => api.get<WorkspaceCatalogueDto>(`/api/workspaces/${id}/catalogue`),
  moveSignature: (signatureId: string, workspaceId: string | null) =>
    api.patch<void>(`/api/signatures/${signatureId}/workspace`, { workspaceId }),
};

export function useWorkspaces() {
  return useQuery({ queryKey: ["workspaces"], queryFn: workspaceApi.list });
}

export function useWorkspaceCatalogue(id: string | undefined) {
  return useQuery({
    queryKey: ["workspaces", id, "catalogue"],
    queryFn: () => workspaceApi.catalogue(id!),
    enabled: !!id,
  });
}

/** Everything that shows workspaces or where signatures sit. */
function useRefresh() {
  const qc = useQueryClient();
  return () => {
    qc.invalidateQueries({ queryKey: ["workspaces"] });
    qc.invalidateQueries({ queryKey: ["signatures"] });
    qc.invalidateQueries({ queryKey: ["signature"] });
  };
}

export function useCreateWorkspace() {
  const refresh = useRefresh();
  return useMutation({ mutationFn: workspaceApi.create, onSuccess: refresh });
}

export function useUpdateWorkspace() {
  const refresh = useRefresh();
  return useMutation({
    mutationFn: ({ id, name, description }: { id: string; name: string; description?: string }) =>
      workspaceApi.update(id, { name, description }),
    onSuccess: refresh,
  });
}

export function useMoveWorkspace() {
  const refresh = useRefresh();
  return useMutation({
    mutationFn: ({ id, parentId }: { id: string; parentId: string | null }) => workspaceApi.move(id, parentId),
    onSuccess: refresh,
  });
}

export function useDeleteWorkspace() {
  const refresh = useRefresh();
  return useMutation({ mutationFn: workspaceApi.remove, onSuccess: refresh });
}

export function useMoveSignature() {
  const refresh = useRefresh();
  return useMutation({
    mutationFn: ({ signatureId, workspaceId }: { signatureId: string; workspaceId: string | null }) =>
      workspaceApi.moveSignature(signatureId, workspaceId),
    onSuccess: refresh,
  });
}

// ── Tree helpers (the list is flat) ──────────────────────────────────

/** The workspaces from the top down to `id` (inclusive). */
export function pathTo(all: WorkspaceDto[] | undefined, id: string | null | undefined): WorkspaceDto[] {
  if (!all || !id) return [];
  const byId = new Map(all.map((w) => [w.id, w]));
  const path: WorkspaceDto[] = [];
  const seen = new Set<string>();
  let cur = byId.get(id);
  while (cur && !seen.has(cur.id)) {
    seen.add(cur.id);
    path.unshift(cur);
    cur = cur.parentId ? byId.get(cur.parentId) : undefined;
  }
  return path;
}

/** The ids of `id` and every workspace beneath it. */
export function subtreeIds(all: WorkspaceDto[] | undefined, id: string): Set<string> {
  const out = new Set<string>([id]);
  if (!all) return out;
  let grew = true;
  while (grew) {
    grew = false;
    for (const w of all)
      if (w.parentId && out.has(w.parentId) && !out.has(w.id)) {
        out.add(w.id);
        grew = true;
      }
  }
  return out;
}

/** "Shop / Sales / Orders" style label for a workspace. */
export function pathLabel(all: WorkspaceDto[] | undefined, id: string | null | undefined): string {
  return pathTo(all, id).map((w) => w.name).join(" / ");
}

/** Options for a "Move to…" picker: the top of the shelf, then every workspace by path. */
export function moveTargets(all: WorkspaceDto[] | undefined, exclude?: Set<string>) {
  const list = (all ?? [])
    .filter((w) => !exclude?.has(w.id))
    .map((w) => ({ value: w.id, label: pathLabel(all, w.id) }))
    .sort((a, b) => a.label.localeCompare(b.label));
  return [{ value: TOP, label: "Top of the shelf (no workspace)" }, ...list];
}

/** Select value meaning "no workspace". */
export const TOP = "__top__";
