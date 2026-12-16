import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { api } from "@/shared/api/client";
import type {
  FunctionFixProposalDto,
  FunctionTestResultDto,
  ProgressStepDto,
  SignatureFunctionDto,
} from "@/shared/api/types";

/**
 * Payload shape for POST / PUT on a single function. Server rebinds
 * SignatureId / FunctionId from the route; passing dummies here is fine.
 */
export interface FunctionInput {
  name: string;
  kind: "state" | "action";
  description: string;
  parametersJsonSchema: string;
  returnsJsonSchema: string;
  preconditions: string;
  body: string;
  order?: number;
}

export const functionsApi = {
  list: (sigId: string) =>
    api.get<SignatureFunctionDto[]>(`/api/signatures/${sigId}/functions`),
  generate: (sigId: string) =>
    api.post<SignatureFunctionDto[]>(`/api/signatures/${sigId}/functions/generate`, {}),
  generateProgress: (sigId: string) =>
    api.get<ProgressStepDto[]>(`/api/signatures/${sigId}/functions/generate/progress`),
  create: (sigId: string, input: FunctionInput) =>
    api.post<SignatureFunctionDto>(`/api/signatures/${sigId}/functions`, input),
  update: (sigId: string, fnId: string, input: FunctionInput) =>
    api.put<SignatureFunctionDto>(`/api/signatures/${sigId}/functions/${fnId}`, {
      // Order is required on the wire; default to 0 if the caller didn't set it.
      order: 0,
      ...input,
    }),
  remove: (sigId: string, fnId: string) =>
    api.del<void>(`/api/signatures/${sigId}/functions/${fnId}`),
  /**
   * Run one function against the live CDP browser. Slow — a Playwright spawn
   * plus real interaction — so callers should show a pending state rather
   * than assume this returns quickly.
   */
  test: (sigId: string, fnId: string, argsJson: string) =>
    api.post<FunctionTestResultDto>(
      `/api/signatures/${sigId}/functions/${fnId}/test`,
      { argsJson }
    ),
  /**
   * Ask the LLM to repair a body that just failed. We post back the failure
   * we already hold rather than making the server re-run the test to
   * rediscover it.
   */
  fix: (sigId: string, fnId: string, body: FixRequest) =>
    api.post<FunctionFixProposalDto>(
      `/api/signatures/${sigId}/functions/${fnId}/fix`,
      body
    ),
};

export interface FixRequest {
  userHint: string;
  errorKind: string | null;
  errorMessage: string | null;
  errorStack: string | null;
  argsJson: string;
  pageUrl: string | null;
  pageTitle: string | null;
  logTail: string;
  /** Plain-text page snapshot from the failed test, if one was captured. */
  failureReport?: string | null;
}

export function useSignatureFunctions(sigId: string | undefined) {
  return useQuery({
    queryKey: ["signature-functions", sigId],
    queryFn: () => functionsApi.list(sigId!),
    enabled: !!sigId,
  });
}

export function useGenerateFunctions(sigId: string | undefined) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: () => functionsApi.generate(sigId!),
    onSuccess: (data) => {
      qc.setQueryData(["signature-functions", sigId], data);
    },
  });
}

/** A build whose last step has not ended is still running on the server. */
export function buildRunning(steps: ProgressStepDto[] | undefined): boolean {
  const last = steps?.[steps.length - 1];
  return !!last && !last.endedAt;
}

/**
 * The steps of this signature's function build: read once, then polled while
 * `building` (this page's request waits) or while the server says a build
 * runs (the page was reloaded mid-build).
 */
export function useBuildProgress(sigId: string | undefined, building: boolean) {
  return useQuery({
    queryKey: ["build-progress", sigId],
    queryFn: () => functionsApi.generateProgress(sigId!),
    enabled: !!sigId,
    refetchInterval: (q) => (building || buildRunning(q.state.data) ? 1500 : false),
    refetchIntervalInBackground: true,
  });
}

export function useCreateFunction(sigId: string | undefined) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (input: FunctionInput) => functionsApi.create(sigId!, input),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["signature-functions", sigId] }),
  });
}

export function useUpdateFunction(sigId: string | undefined) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ fnId, input }: { fnId: string; input: FunctionInput }) =>
      functionsApi.update(sigId!, fnId, input),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["signature-functions", sigId] }),
  });
}

export function useDeleteFunction(sigId: string | undefined) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (fnId: string) => functionsApi.remove(sigId!, fnId),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["signature-functions", sigId] }),
  });
}

/**
 * A function test mutates the live page but no server state, so there is
 * nothing to invalidate — the result is returned to the caller and rendered
 * in place.
 */
export function useTestFunction(sigId: string | undefined) {
  return useMutation({
    mutationFn: ({ fnId, argsJson }: { fnId: string; argsJson: string }) =>
      functionsApi.test(sigId!, fnId, argsJson),
  });
}

/** Returns a proposal; nothing is persisted until the caller applies it. */
export function useFixFunction(sigId: string | undefined) {
  return useMutation({
    mutationFn: ({ fnId, body }: { fnId: string; body: FixRequest }) =>
      functionsApi.fix(sigId!, fnId, body),
  });
}
