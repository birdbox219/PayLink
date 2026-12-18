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
        detail: "The payment amount is reserved while we send your payment to the biller.",
        isTerminal: false,
      };
    case "SentToBiller":
      return {
        label: "Processing — funds held",
        tone: "held",
        detail: "Sent to the biller. Your funds stay reserved until they confirm or decline.",
        isTerminal: false,
      };
    case "Unknown":
      return {
        label: "Processing — funds held",
        tone: "held",
        detail: "Waiting for the biller's final confirmation. Your money stays safely reserved while we check.",
        isTerminal: false,
      };
    case "Completed":
      return {
        label: "Paid",
        tone: "paid",
        detail: "Confirmed by the biller and paid.",
        isTerminal: true,
      };
    case "Failed":
    case "Refunded":
      return {
        label: "Refused — funds returned",
        tone: "refused",
        detail: "The biller could not accept this payment, so all reserved money was returned to your Available Balance.",
        isTerminal: state === "Refunded",
      };
    case "Rejected":
      return {
        label: "Declined — no funds held",
        tone: "rejected",
        detail: "Payment could not start (for example, insufficient balance or limit reached). No money was taken.",
        isTerminal: true,
      };
    default:
      return {
        label: state || "Initiated",
        tone: "neutral",
        detail: "Payment started.",
        isTerminal: false,
      };
  }
}
