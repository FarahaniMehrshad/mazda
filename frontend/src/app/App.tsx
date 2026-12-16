import { ManualOnlyRoute } from "@/features/signatures/ManualOnlyRoute";
import { useEffect } from "react";
import { BrowserRouter, Routes, Route, Navigate } from "react-router-dom";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { RequireAuth } from "./RequireAuth";
import { LlmActivityBar } from "@/shared/components/LlmActivityBar";
import { useAuthStore } from "@/features/auth/useAuth";
import { AuthPage } from "@/features/auth/AuthPage";
import { StudioPage } from "@/features/studio/StudioPage";
import { LibraryPage } from "@/features/signatures/LibraryPage";
import { UploadPage } from "@/features/signatures/UploadPage";
import { EditorPage } from "@/features/signatures/EditorPage";
import { InformationalReviewPage } from "@/features/signatures/InformationalReviewPage";
import { RelationshipsPage } from "@/features/signatures/RelationshipsPage";
import { UserFlowsPage } from "@/features/signatures/UserFlowsPage";
import { FunctionsPage } from "@/features/signatures/FunctionsPage";
import { LearnPage } from "@/features/recordings/LearnPage";
import { ValidationPage } from "@/features/validation/ValidationPage";
import { TracePage } from "@/features/traces/TracePage";
import { RunPage } from "@/features/generation/RunPage";
import { WorkspacePage } from "@/features/workspaces/WorkspacePage";
import { RunsPage } from "@/features/generation/RunsPage";
import { McpServerPage } from "@/features/mcp/McpServerPage";
import { SettingsPage } from "@/features/settings/SettingsPage";
import { UsagePage } from "@/features/usage/UsagePage";

const qc = new QueryClient({
  defaultOptions: {
    queries: { staleTime: 30_000, retry: 1, refetchOnWindowFocus: false },
  },
});

export function App() {
  const hydrate = useAuthStore((s) => s.hydrate);
  useEffect(() => {
    hydrate();
  }, [hydrate]);

  return (
    <QueryClientProvider client={qc}>
      <BrowserRouter>
        <Routes>
          <Route path="/login" element={<AuthPage />} />
          <Route path="/" element={<RequireAuth><StudioPage /></RequireAuth>} />
          <Route path="/signatures" element={<RequireAuth><LibraryPage /></RequireAuth>} />
          <Route path="/signatures/new" element={<RequireAuth><UploadPage /></RequireAuth>} />
          <Route path="/signatures/:id" element={<RequireAuth><ManualOnlyRoute><EditorPage /></ManualOnlyRoute></RequireAuth>} />
          <Route path="/signatures/:id/informational" element={<RequireAuth><ManualOnlyRoute><InformationalReviewPage /></ManualOnlyRoute></RequireAuth>} />
          <Route path="/signatures/:id/relationships" element={<RequireAuth><ManualOnlyRoute><RelationshipsPage /></ManualOnlyRoute></RequireAuth>} />
          <Route path="/signatures/:id/flows" element={<RequireAuth><ManualOnlyRoute><UserFlowsPage /></ManualOnlyRoute></RequireAuth>} />
          <Route path="/signatures/:id/functions" element={<RequireAuth><FunctionsPage /></RequireAuth>} />
          {/* "Learn by watching" — record a session on the attached tab. */}
          <Route path="/signatures/:id/learn" element={<RequireAuth><LearnPage /></RequireAuth>} />
          <Route path="/signatures/:id/validate" element={<RequireAuth><ValidationPage /></RequireAuth>} />
          <Route path="/traces/:id" element={<RequireAuth><TracePage /></RequireAuth>} />
          {/*
            RunPage handles both entry paths — from a signature (fresh run,
            :sigId in the route) and from an existing run (:id in the route).
            The component reads whichever param is present and behaves
            accordingly.
          */}
          <Route path="/signatures/:sigId/run" element={<RequireAuth><RunPage /></RequireAuth>} />
          {/* Workspaces: folders of signatures; a workspace run uses every signature beneath it. */}
          <Route path="/workspaces/:id" element={<RequireAuth><WorkspacePage /></RequireAuth>} />
          <Route path="/workspaces/:wsId/run" element={<RequireAuth><RunPage /></RequireAuth>} />
          <Route path="/runs/:id" element={<RequireAuth><RunPage /></RequireAuth>} />
          <Route path="/runs" element={<RequireAuth><RunsPage /></RequireAuth>} />
          <Route path="/mcp" element={<RequireAuth><McpServerPage /></RequireAuth>} />
          <Route path="/settings" element={<RequireAuth><SettingsPage /></RequireAuth>} />
          <Route path="/usage" element={<RequireAuth><UsagePage /></RequireAuth>} />
          <Route path="*" element={<Navigate to="/" replace />} />
        </Routes>
        {/* On every page: what Mazda is waiting for from the AI, and for how long. */}
        <LlmActivityBar />
      </BrowserRouter>
    </QueryClientProvider>
  );
}
