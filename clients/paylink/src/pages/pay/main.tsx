import "../../styles/index.css";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { AppShell } from "../../components/AppShell";
import { PayBillPage } from "./PayBillPage";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <AppShell currentPage="pay" requiredRoles={["Customer"]}>
      {(session) => session && <PayBillPage session={session} />}
    </AppShell>
  </StrictMode>,
);
