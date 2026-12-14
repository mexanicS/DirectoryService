import { ApiError } from "./api-error";
import { API_BASE_PATH } from "./config";
import type { ApiEnvelope, ApiErrorDetail } from "./types";

type RequestOptions = {
  signal?: AbortSignal;
  accessToken?: string;
};

type GetOptions = RequestOptions & {
  query?: Record<string, string | number>;
};

async function request<T>(path: string, init: RequestInit, accessToken?: string): Promise<T> {
  const endpoint = path.replace(/^\/+|\/+$/g, "");
  const headers = new Headers(init.headers);
  headers.set("Accept", "application/json");
  if (accessToken) {
    headers.set("Authorization", "Bearer " + accessToken);
  }
  let response: Response;
  try {
    response = await fetch(API_BASE_PATH + "/" + endpoint, {
      ...init,
      headers,
      cache: "no-store",
    });
  } catch (error) {
    if (init.signal?.aborted) throw error;
    throw new ApiError("Не удалось связаться с сервером. Попробуйте ещё раз.", 0);
  }

  let envelope: ApiEnvelope<T> | null = null;

  try {
    envelope = await response.json();
  } catch (error) {
    if (init.signal?.aborted) throw error;
    if (response.ok) {
      throw new ApiError("Сервер вернул некорректный ответ.", response.status);
    }
  }

  const errors = Array.isArray(envelope?.errorList)
    ? envelope.errorList.filter((error): error is ApiErrorDetail =>
        error !== null &&
        typeof error === "object" &&
        typeof error.code === "string" &&
        typeof error.message === "string" &&
        typeof error.type === "number",
      )
    : [];

  if (!response.ok || envelope?.isError || errors.length > 0) {
    const fallback = response.status >= 500
      ? "Сервис временно недоступен. Попробуйте ещё раз."
      : "Не удалось выполнить запрос (код " + response.status + ").";

    throw new ApiError(
      errors.map((error) => error.message).join(" ") || fallback,
      response.status,
      errors,
    );
  }

  if (envelope?.isError !== false || envelope.result == null) {
    throw new ApiError("Сервер вернул некорректный ответ.", response.status);
  }

  return envelope.result;
}

function get<T>(path: string, options: GetOptions = {}): Promise<T> {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(options.query ?? {})) {
    params.set(key, String(value));
  }

  const endpoint = path.replace(/^\/+|\/+$/g, "");
  const query = params.size > 0 ? "?" + params.toString() : "";
  return request<T>(endpoint + query, {
    method: "GET",
    redirect: options.accessToken ? "error" : undefined,
    signal: options.signal,
  }, options.accessToken);
}

function post<T>(path: string, body: unknown, options: RequestOptions = {}): Promise<T> {
  const headers = new Headers();
  if (body !== undefined) {
    headers.set("Content-Type", "application/json");
  }

  return request<T>(path, {
    method: "POST",
    headers,
    body: JSON.stringify(body),
    redirect: "error",
    signal: options.signal,
  }, options.accessToken);
}

export const httpClient = { get, post };
