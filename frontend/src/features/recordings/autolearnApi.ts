import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { api } from "@/shared/api/client";
import type {
  AutoLearnApplyResultDto,
  AutoLearnRunDto,
  RecordingProposalDto,
} from "@/shared/api/types";

export interface StartAutoLearnInput {
  /** How long Mazda explores (1–120). */
  minutes: number;
  /** What to explore first, in the author's words. */
  focus?: string;
  /** The author accepts responsibility for whatever the agent does. Required. */
  acceptRisk: boolean;
  allowedOrigins?: string[];
}

/**
 * "Learn automatically": Claude Code or Codex explores the attached tab for the minutes
 * the author picks, one section (area + intent) at a time. Each section is its
 * own small recording, analyzed on its own.
 */
/** A function another signature of the app already has, which learning reuses. */
export interface UsableFunctionDto {
  /** The name the explorer calls it by, like "Orders.AddOrder". */
  name: string;
  kind: "State" | "Action";
  description: string;
  signature: string;
  /** Its workspace path, like "Tart › کارت‌ها". */
  path: string;
}

export const autolearnApi = {
  usableFunctions: (sigId: string) =>
    api.get<UsableFunctionDto[]>(`/api/signatures/${sigId}/usable-functions`),
  list: (sigId: string) =>
    api.get<AutoLearnRunDto[]>(`/api/signatures/${sigId}/autolearn`),
  start: (sigId: string, body: StartAutoLearnInput) =>
    api.post<AutoLearnRunDto>(`/api/signatures/${sigId}/autolearn`, body),
  get: (id: string) => api.get<AutoLearnRunDto>(`/api/autolearn/${id}`),
  stop: (id: string) =>
    api.post<AutoLearnRunDto>(`/api/autolearn/${id}/stop`, {}),
  apply: (id: string, body: { sectionIds?: string[]; area?: string }) =>
    api.post<AutoLearnApplyResultDto>(`/api/autolearn/${id}/apply`, body),
  remove: (id: string) => api.del<void>(`/api/autolearn/${id}`),
  /** The proposal a section's recording got when its analysis ran. */
  proposal: (recordingId: string) =>
    api.get<RecordingProposalDto>(`/api/recordings/${recordingId}/proposal`),
};

const listKey = (sigId: string | undefined) => ["autolearn", sigId];

export function useAutoLearnRuns(sigId: string | undefined) {
  return useQuery({
    queryKey: listKey(sigId),
    queryFn: () => autolearnApi.list(sigId!),
    enabled: !!sigId,
  });
}

function useSetRun(sigId: string | undefined) {
  const qc = useQueryClient();
  return (run: AutoLearnRunDto) => {
    qc.setQueryData<AutoLearnRunDto[]>(listKey(sigId), (xs) => {
      if (!xs) return [run];
      return xs.some((r) => r.id === run.id)
        ? xs.map((r) => (r.id === run.id ? run : r))
        : [run, ...xs];
    });
  };
}

/** The functions learning this signature may reuse (other signatures of its app), nearest first. */
export function useUsableFunctions(sigId: string | undefined) {
  return useQuery({
    queryKey: ["usable-functions", sigId],
    queryFn: () => autolearnApi.usableFunctions(sigId!),
    enabled: !!sigId,
    staleTime: 30_000,
  });
}

export function useStartAutoLearn(sigId: string | undefined) {
  const set = useSetRun(sigId);
  return useMutation({
    mutationFn: (body: StartAutoLearnInput) => autolearnApi.start(sigId!, body),
    onSuccess: set,
  });
}

export function useStopAutoLearn(sigId: string | undefined) {
  const set = useSetRun(sigId);
  return useMutation({ mutationFn: autolearnApi.stop, onSuccess: set });
}

export function useDeleteAutoLearn(sigId: string | undefined) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: autolearnApi.remove,
    onSuccess: () => qc.invalidateQueries({ queryKey: listKey(sigId) }),
  });
}

export function useApplyAutoLearn(sigId: string | undefined) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, sectionIds, area }: { id: string; sectionIds?: string[]; area?: string }) =>
      autolearnApi.apply(id, { sectionIds, area }),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ["recordings", sigId] });
      qc.invalidateQueries({ queryKey: ["recording-proposal"] });
      qc.invalidateQueries({ queryKey: ["signatures"] });
      qc.invalidateQueries({ queryKey: ["signature", sigId] });
    },
  });
}

export function useRefreshAutoLearn(sigId: string | undefined) {
  const qc = useQueryClient();
  return () => {
    qc.invalidateQueries({ queryKey: listKey(sigId) });
    qc.invalidateQueries({ queryKey: ["recordings", sigId] });
  };
}
