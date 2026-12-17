export type PaymentBadgeTone = "held" | "paid" | "refused" | "rejected" | "neutral";

export type PaymentStatePresentation = {
  label: string;
  tone: PaymentBadgeTone;
  detail: string;
  isTerminal: boolean;
};

export function describePaymentState(state: string): PaymentStatePresentation {
  switch (state) {
    case "FundsHeld":
      return {
        label: "Processing — funds held",
        tone: "held",
        detail: "Your funds are reserved (held) while the payment is queued for biller dispatch.",
        isTerminal: false,
      };
    case "SentToBiller":
      return {
        label: "Processing — funds held",
        tone: "held",
        detail: "Sent to the biller. Funds remain held until the biller confirms or refuses.",
        isTerminal: false,
      };
    case "Unknown":
      return {
        label: "Processing — funds held",
        tone: "held",
        detail: "Awaiting final biller confirmation. Funds remain safely held during verification checks.",
        isTerminal: false,
      };
    case "Completed":
      return {
        label: "Paid",
        tone: "paid",
        detail: "Payment confirmed by the biller and settled from held funds.",
        isTerminal: true,
      };
    case "Failed":
    case "Refunded":
      return {
        label: "Refused — funds returned",
        tone: "refused",
        detail: "Biller refused the transaction. All reserved funds have been returned to Available balance.",
        isTerminal: state === "Refunded",
      };
    case "Rejected":
      return {
        label: "Declined — no funds held",
        tone: "rejected",
        detail: "Declined before reserving funds. Your Available balance was not debited.",
        isTerminal: true,
      };
    default:
      return {
        label: state || "Initiated",
        tone: "neutral",
        detail: "Payment initialized.",
        isTerminal: false,
      };
  }
}
