import "../../styles/index.css";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { AppShell } from "../../components/AppShell";
import { AuthPage } from "./AuthPage";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <AppShell currentPage="auth">
      {(session) => <AuthPage session={session} />}
    </AppShell>
  </StrictMode>,
);
