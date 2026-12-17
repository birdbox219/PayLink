import "../../styles/index.css";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { AppShell } from "../../components/AppShell";
import { AdminPage } from "./AdminPage";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <AppShell currentPage="admin" requiredRoles={["Admin", "Auditor"]}>
      {(session) => session && <AdminPage session={session} />}
    </AppShell>
  </StrictMode>,
);
