import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { api } from "@/shared/api/client";
import type { ValidationRunDto } from "@/shared/api/types";

export interface StartValidationInput {
  /** Only these functions; omit for the whole catalogue. */
  functionIds?: string[];
  /** A note for the agent, in the author's words. */
  hint?: string;
  /** The author accepts responsibility for whatever the functions and the agent do. Required. */
  acceptRisk: boolean;
  allowedOrigins?: string[];
}

/**
 * "Validate": the agent (Claude Code or Codex) runs each function on its own in
 * the attached tab, checks what it did, and fixes the body when it did not do
 * its job. A fix is kept only after the new body passed twice.
 */
export const validationApi = {
  list: (sigId: string) => api.get<ValidationRunDto[]>(`/api/signatures/${sigId}/validations`),
  start: (sigId: string, body: StartValidationInput) =>
    api.post<ValidationRunDto>(`/api/signatures/${sigId}/validations`, body),
  get: (id: string) => api.get<ValidationRunDto>(`/api/validations/${id}`),
  stop: (id: string) => api.post<ValidationRunDto>(`/api/validations/${id}/stop`, {}),
  revert: (id: string, resultId: string) =>
    api.post<ValidationRunDto>(`/api/validations/${id}/revert`, { resultId }),
  remove: (id: string) => api.del<void>(`/api/validations/${id}`),
};

const listKey = (sigId: string | undefined) => ["validations", sigId];

export function useValidations(sigId: string | undefined) {
  return useQuery({
    queryKey: listKey(sigId),
    queryFn: () => validationApi.list(sigId!),
    enabled: !!sigId,
  });
}

function useSetRun(sigId: string | undefined) {
  const qc = useQueryClient();
  return (run: ValidationRunDto) => {
    qc.setQueryData<ValidationRunDto[]>(listKey(sigId), (xs) => {
      if (!xs) return [run];
      return xs.some((r) => r.id === run.id) ? xs.map((r) => (r.id === run.id ? run : r)) : [run, ...xs];
    });
  };
}

export function useStartValidation(sigId: string | undefined) {
  const set = useSetRun(sigId);
  return useMutation({
    mutationFn: (body: StartValidationInput) => validationApi.start(sigId!, body),
    onSuccess: set,
  });
}

export function useStopValidation(sigId: string | undefined) {
  const set = useSetRun(sigId);
  return useMutation({ mutationFn: validationApi.stop, onSuccess: set });
}

export function useRevertValidationFix(sigId: string | undefined) {
  const set = useSetRun(sigId);
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ id, resultId }: { id: string; resultId: string }) => validationApi.revert(id, resultId),
    onSuccess: (run) => {
      set(run);
      qc.invalidateQueries({ queryKey: ["signature-functions", sigId] });
    },
  });
}

export function useDeleteValidation(sigId: string | undefined) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: validationApi.remove,
    onSuccess: () => qc.invalidateQueries({ queryKey: listKey(sigId) }),
  });
}

export function useRefreshValidations(sigId: string | undefined) {
  const qc = useQueryClient();
  return () => {
    qc.invalidateQueries({ queryKey: listKey(sigId) });
    qc.invalidateQueries({ queryKey: ["signature-functions", sigId] });
  };
}
