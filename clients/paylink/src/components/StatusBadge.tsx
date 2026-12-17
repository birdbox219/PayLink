import { describePaymentState } from "../lib/paymentLabels";

export function StatusBadge({ state }: { state: string }) {
  const info = describePaymentState(state);
  const symbol =
    info.tone === "paid"
      ? "✓"
      : info.tone === "held"
        ? "⧖"
        : info.tone === "refused"
          ? "↩"
          : info.tone === "rejected"
            ? "✕"
            : "•";

  return (
    <span className={`badge badge-${info.tone}`}>
      <span aria-hidden="true">{symbol}</span>
      <span>{info.label}</span>
    </span>
  );
}
