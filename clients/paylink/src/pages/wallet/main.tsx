import "../../styles/index.css";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { AppShell } from "../../components/AppShell";
import { WalletPage } from "./WalletPage";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <AppShell currentPage="wallet" requiredRoles={["Customer", "Agent"]}>
      {(session) => session && <WalletPage session={session} />}
    </AppShell>
  </StrictMode>,
);
