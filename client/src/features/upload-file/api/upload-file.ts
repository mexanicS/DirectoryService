import { ApiError } from "@/shared/api/api-error";
import { httpClient } from "@/shared/api/http-client";

type FilePurpose =
  | { kind: "IMAGE"; usageType: "AVATAR" | "COURSE_COVER" | "MARKDOWN_IMAGE" | "PREVIEW" }
  | { kind: "DOCUMENT"; usageType: "ATTACHMENT" };

type FileBinding =
  | { draftId: string; entityReference?: never }
  | { draftId?: never; entityReference: { type: string; id: string } };

type UploadDestination = FilePurpose & FileBinding;

type PresignedRequest<Method extends "PUT" | "GET"> = {
  url: string;
  method: Method;
  expiresAtUtc: string;
  requiredHeaders: Record<string, string>;
};

type InitiateUploadResponse = {
  fileId: string;
  status: "UPLOADING";
  upload: PresignedRequest<"PUT">;
};

type FileRequestOptions = {
  accessToken?: string;
  signal?: AbortSignal;
};

type CompleteUploadResponse = {
  fileId: string;
  status: "READY";
};

type GetFileResponse = CompleteUploadResponse & {
  metadata: { fileName: string };
  content: PresignedRequest<"GET">;
};

export async function uploadFileContent(
  file: File,
  destination: UploadDestination,
  options: FileRequestOptions = {},
): Promise<string> {
  const { signal } = options;
  const { fileId, upload } = await httpClient.post<InitiateUploadResponse>(
    "files/uploads",
    {
      fileName: file.name,
      contentType: file.type,
      sizeBytes: file.size,
      ...destination,
    },
    options,
  );

  // JWT относится только к API приложения. Запрос к MinIO использует подпись и заголовки из ответа.
  let response: Response;
  try {
    response = await fetch(upload.url, {
      method: upload.method,
      headers: upload.requiredHeaders,
      body: file,
      credentials: "omit",
      redirect: "error",
      signal,
    });
  } catch (error) {
    if (signal?.aborted) throw error;
    throw new ApiError("Не удалось связаться с хранилищем. Попробуйте загрузить файл ещё раз.", 0);
  }

  if (response.status === 412) {
    throw new ApiError("По этой ссылке уже загружен файл. Начните новую загрузку.", response.status);
  }

  if (!response.ok) {
    throw new ApiError("Хранилище отклонило загрузку. Попробуйте загрузить файл ещё раз.", response.status);
  }

  return fileId;
}

export async function confirmFileUpload(fileId: string, options: FileRequestOptions = {}): Promise<void> {
  const path = `files/${encodeURIComponent(fileId)}`;
  const completed = await httpClient.post<CompleteUploadResponse>(path + "/complete", undefined, options)
    .catch((error: unknown) => {
      if (error instanceof ApiError && error.status === 409 &&
        error.errors.some(({ code }) => code === "file.invalid_transition" || code === "file.concurrent_update")) {
        // Ответ первого completion мог потеряться. GET показывает, успел ли файл перейти в READY.
        return httpClient.get<CompleteUploadResponse>(path, options);
      }

      throw error;
    });
  if (completed.status !== "READY" || completed.fileId !== fileId) {
    throw new ApiError("Сервис не подтвердил готовность файла.", 200);
  }
}

export async function downloadFile(
  fileId: string,
  options: FileRequestOptions = {},
): Promise<{ fileName: string; blob: Blob }> {
  const { metadata, content } = await httpClient.get<GetFileResponse>(
    `files/${encodeURIComponent(fileId)}`, options,
  );

  // Ссылку получаем у File Service, а содержимое файла браузер читает напрямую из MinIO.
  try {
    const response = await fetch(content.url, {
      method: content.method,
      headers: content.requiredHeaders,
      credentials: "omit",
      redirect: "error",
      signal: options.signal,
    });
    if (!response.ok) {
      throw new ApiError("Хранилище не выдало файл. Попробуйте скачать его ещё раз.", response.status);
    }

    return { fileName: metadata.fileName, blob: await response.blob() };
  } catch (error) {
    if (options.signal?.aborted || error instanceof ApiError) throw error;
    throw new ApiError("Не удалось скачать файл из хранилища. Попробуйте ещё раз.", 0);
  }
}
