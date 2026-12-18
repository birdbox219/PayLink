export type AuthRole = "Customer" | "Agent" | "Support" | "Admin" | "Auditor";
export type KycTier = "Basic" | "Verified";
export type AccountStatus = "Active" | "Suspended";

export type AuthTokenResponse = {
  accessToken?: string;
  tokenType: string;
  accessTokenExpiresAt: string;
  refreshToken?: string;
  refreshTokenExpiresAt: string;
  userId: string;
  role: AuthRole;
  kycTier: KycTier;
  status: AccountStatus;
};

export type AuthSession = AuthTokenResponse;

export type RegisterWalletSummary = {
  walletId: string;
  currency: string;
  availableBalance: string;
  heldBalance: string;
};

export type RegisterResponse = {
  userId: string;
  name: string;
  email: string;
  phone: string;
  role: AuthRole;
  kycLevel: KycTier;
  status: AccountStatus;
  wallet: RegisterWalletSummary;
  createdAt: string;
};

export type WalletResponse = {
  walletId: string;
  ownerId: string;
  currency: string;
  availableBalance: string;
  heldBalance: string;
  createdAt: string;
};

export type LedgerPostingResponse = {
  id: string;
  timestamp: string;
  type: string;
  bucket: "Available" | "Held" | string;
  signedAmount: string;
  currency: string;
  reference: string;
  journalId: string;
  lineNo: number;
  paymentId: string | null;
};

export type WalletLedgerPageResponse = {
  walletId: string;
  currency: string;
  availableBalance: string;
  heldBalance: string;
  items: LedgerPostingResponse[];
  nextCursor: string | null;
  hasMore: boolean;
  limit: number;
};

export type TopUpCreatedResponse = {
  reference: string;
  walletId: string;
  method: string;
  amount: string;
  currency: string;
  status: string;
  gatewayReference: string;
  journalId: string;
  availableBalance: string;
  createdAt: string;
};

export type AgentCashInCreatedResponse = {
  reference: string;
  method: string;
  sourceFloatWalletId: string;
  targetWalletId: string;
  amount: string;
  commission: string;
  currency: string;
  status: string;
  journalId: string;
  createdAt: string;
};

export type TopUpLookupResponse = {
  reference: string;
  walletId: string;
  sourceFloatWalletId: string | null;
  method: string;
  amount: string;
  currency: string;
  status: string;
  gatewayReference: string | null;
  journalId: string | null;
  createdAt: string;
};

export type KycCaseResponse = {
  id: string;
  subjectUserId: string;
  reviewerId: string | null;
  evidenceReference: string;
  decision: "Pending" | "Approved" | "Declined";
  reason: string | null;
  createdAt: string;
  reviewedAt: string | null;
};

export type MyKycResponse = {
  userId: string;
  kycTier: KycTier;
  latestRequest: KycCaseResponse | null;
};

export type PendingKycRequestResponse = {
  id: string;
  subjectUserId: string;
  subjectName: string;
  currentKycTier: KycTier;
  evidenceReference: string;
  decision: "Pending";
  createdAt: string;
};

export type KycDecisionResponse = {
  id: string;
  subjectUserId: string;
  reviewerId: string;
  resultingKycTier: KycTier;
  evidenceReference: string;
  decision: "Approved" | "Declined";
  reason: string | null;
  createdAt: string;
  reviewedAt: string;
};

export type AccountRestrictionView = {
  id: string;
  userId: string;
  kind: "ManualBlock" | "VelocityBlock";
  reason: string;
  createdAtUtc: string;
  expiresAtUtc: string | null;
};

export type CatalogBiller = {
  code: string;
  name: string;
  adapter: string;
  active: boolean;
  version: number;
};

export type ServiceInputField = {
  name: string;
  type: "text" | "phone" | "decimal";
  required: boolean;
};

export type ServiceDefinitionDto = {
  name: string;
  active: boolean;
  inquiryMode: "live" | "declared" | "batch";
  minimum: string;
  maximum: string;
  fields: ServiceInputField[];
};

export type CatalogServiceResponse = {
  billerCode: string;
  code: string;
  definition: ServiceDefinitionDto;
  version: number;
};

export type BillInquiryRequest = {
  billerCode: string;
  serviceCode: string;
  accountReference: string;
  declaredPrincipal?: string;
};

export type BillInquiryResponse = {
  unverified?: boolean;
  quoteId: string;
  channel: "Direct" | "RetailAgent";
  billerCode: string;
  serviceCode: string;
  accountReference: string;
  invoiceId: string | null;
  billingPeriod: string | null;
  principal: string;
  fee: string;
  total: string;
  commission: string;
  currency: string;
  pricingVersion: string;
  expiresAtUtc: string;
};

export type AuthorizePaymentRequest = {
  quoteId: string;
  authorizedTotal: string;
  currency: string;
  buyerPhone?: string | null;
};

export type PaymentState =
  | "Initiated"
  | "FundsHeld"
  | "SentToBiller"
  | "Unknown"
  | "Completed"
  | "Rejected"
  | "Failed"
  | "Refunded";

export type PaymentCreationResponse = {
  reference: string;
  state: PaymentState;
  statusUrl: string;
};

export type PaymentResponse = {
  externalReference?: string | null;
  failureReason?: string | null;
  paymentId: string;
  reference: string;
  ownerId: string;
  payerId: string;
  agentId: string | null;
  fundingWalletId: string;
  channel: "Direct" | "RetailAgent";
  state: PaymentState;
  businessDate: string;
  principal: string;
  fee: string;
  total: string;
  commission: string;
  currency: string;
  createdAt: string;
};

export type DisputeView = {
  disputeId: string;
  paymentReference: string;
  reason: string;
  status: "Pending" | "Approved" | "Declined";
  channel: "Direct" | "RetailAgent";
  refundAmount: string;
  currency: string;
  refundReference: string | null;
  fundingBasis: "BillerReversal" | "PayLinkRedress" | null;
  cashReturnStatus: "NotApplicable" | "AwaitingCashReturn" | "CashReturned";
  cashReturnReference: string | null;
  createdAtUtc: string;
  decidedAtUtc: string | null;
};

export type DeliveryDestinationResponse = {
  id: string;
  channel: "Sms" | "Push";
  addressOrToken: string;
  enabled: boolean;
  createdAtUtc: string;
};

export type LedgerFinding = {
  issue: string;
  reference: string;
  bucket: string | null;
  actual: number;
  expected: number;
};

export type LedgerIntegrityReport = {
  businessDate: string;
  findings: LedgerFinding[];
  isClean: boolean;
  variance: number;
};

export type AuditEventView = {
  id: string;
  actorUserId: string | null;
  actorJob: string | null;
  entityType: string;
  entityRef: string;
  action: string;
  reason: string | null;
  correlationId: string | null;
  maskedBefore: string | null;
  maskedAfter: string | null;
  atUtc: string;
};
