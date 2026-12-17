import "../../styles/index.css";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { AppShell } from "../../components/AppShell";
import { SupportPage } from "./SupportPage";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <AppShell currentPage="support" requiredRoles={["Support", "Admin"]}>
      {(session) => session && <SupportPage session={session} />}
    </AppShell>
  </StrictMode>,
);
