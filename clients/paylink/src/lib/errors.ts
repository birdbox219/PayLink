export class ApiError extends Error {
  readonly status: number;
  readonly code?: string;
  readonly fieldErrors?: Record<string, string[]>;
  readonly reference?: string;
  readonly state?: string;

  constructor(
    message: string,
    status: number,
    options?: {
      code?: string;
      fieldErrors?: Record<string, string[]>;
      reference?: string;
      state?: string;
    },
  ) {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.code = options?.code;
    this.fieldErrors = options?.fieldErrors;
    this.reference = options?.reference;
    this.state = options?.state;
  }
}

function defaultStatusMessage(status: number): string {
  if (status === 401) return "Your session is missing or expired. Please sign in again.";
  if (status === 403) return "You do not have permission for this action.";
  if (status === 404) return "Requested resource was not found.";
  if (status === 409) return "Conflict detected with the current resource state.";
  if (status === 412) return "Another update changed this record. Reload and retry.";
  if (status === 428) return "Required version header (If-Match) is missing.";
  if (status === 429) return "Too many attempts right now. Please wait before retrying.";
  return `Request failed (${status}).`;
}

export async function parseApiError(response: Response): Promise<ApiError> {
  const status = response.status;
  const retry = response.headers.get("Retry-After");
  const suffix = status === 429 && retry ? ` Retry after ${retry} seconds.` : "";
  const raw = await response.text().catch(() => "");
  const trimmed = raw.trim();

  if (!trimmed) {
    return new ApiError(defaultStatusMessage(status) + suffix, status);
  }

  try {
    const body = JSON.parse(trimmed) as {
      title?: unknown;
      detail?: unknown;
      message?: unknown;
      error?: unknown;
      code?: unknown;
      reference?: unknown;
      state?: unknown;
      errors?: unknown;
    };

    const fieldErrors =
      body.errors && typeof body.errors === "object"
        ? (body.errors as Record<string, string[]>)
        : undefined;

    const firstFieldMessage = fieldErrors
      ? Object.values(fieldErrors).flat().find((msg) => typeof msg === "string" && msg.length > 0)
      : undefined;

    const message =
      (typeof body.message === "string" && body.message) ||
      (typeof body.title === "string" && body.title) ||
      (typeof body.error === "string" && body.error) ||
      (typeof body.detail === "string" && body.detail) ||
      firstFieldMessage ||
      defaultStatusMessage(status);

    return new ApiError(message + suffix, status, {
      code: typeof body.code === "string" ? body.code : undefined,
      fieldErrors,
      reference: typeof body.reference === "string" ? body.reference : undefined,
      state: typeof body.state === "string" ? body.state : undefined,
    });
  } catch {
    const unquoted = trimmed.replace(/^"(.*)"$/, "$1");
    return new ApiError((unquoted || defaultStatusMessage(status)) + suffix, status);
  }
}
