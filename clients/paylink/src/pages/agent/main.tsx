import "../../styles/index.css";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { AppShell } from "../../components/AppShell";
import { AgentPage } from "./AgentPage";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <AppShell currentPage="agent" requiredRoles={["Agent"]}>
      {(session) => session && <AgentPage session={session} />}
    </AppShell>
  </StrictMode>,
);
