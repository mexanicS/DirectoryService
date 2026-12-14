"use client";

import { useState, type FormEvent } from "react";
import { ApiError } from "@/shared/api/api-error";
import { Button } from "@/shared/ui/button";
import { confirmFileUpload, downloadFile, uploadFileContent } from "../api/upload-file";

const purposes = {
  AVATAR: "Аватар",
  COURSE_COVER: "Обложка курса",
  MARKDOWN_IMAGE: "Изображение в Markdown",
  PREVIEW: "Превью",
  ATTACHMENT: "Документ",
};

const showDevToken = process.env.NODE_ENV === "development";

type UploadedFile = { fileId: string; status: "pending" | "ready" };
type Operation = "uploading" | "confirming" | "downloading";
const submitLabels = {
  uploading: "Загрузка…",
  confirming: "Подтверждение…",
  downloading: "Загрузить",
};

export function FileUploadForm() {
  const [accessToken, setAccessToken] = useState("");
  const [file, setFile] = useState<File | null>(null);
  const [usage, setUsage] = useState<keyof typeof purposes>("ATTACHMENT");
  const [operation, setOperation] = useState<Operation | null>(null);
  const [uploadedFile, setUploadedFile] = useState<UploadedFile | null>(null);
  const [error, setError] = useState<string | null>(null);
  const token = showDevToken ? accessToken.trim() || undefined : undefined;
  const busy = operation !== null;
  const pending = uploadedFile?.status === "pending";
  const submitLabel = operation ? submitLabels[operation] : pending ? "Повторить подтверждение" : "Загрузить";

  function resetUpload() {
    setUploadedFile(null);
    setError(null);
  }

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!file || busy) return;

    setError(null);
    let fileId = pending ? uploadedFile.fileId : undefined;

    try {
      if (!fileId) {
        setOperation("uploading");
        setUploadedFile(null);
        const draftId = crypto.randomUUID();
        const destination = usage === "ATTACHMENT"
          ? { kind: "DOCUMENT" as const, usageType: usage, draftId }
          : { kind: "IMAGE" as const, usageType: usage, draftId };
        fileId = await uploadFileContent(file, destination, { accessToken: token });
        // После PUT сохраняем ID, чтобы следующий клик мог повторить подтверждение этого файла.
        setUploadedFile({ fileId, status: "pending" });
      }

      setOperation("confirming");
      await confirmFileUpload(fileId, { accessToken: token });
      setUploadedFile({ fileId, status: "ready" });
    } catch (error) {
      if (error instanceof ApiError && error.status === 401 && token) {
        setError("Сервис не принял JWT. Проверьте срок действия токена и адрес File Service.");
      } else {
        const message = fileId
          ? "Не удалось подтвердить загрузку. Попробуйте ещё раз."
          : "Не удалось загрузить файл. Попробуйте ещё раз.";
        setError(error instanceof ApiError ? error.message : message);
      }
    } finally {
      setOperation(null);
    }
  }

  async function handleDownload() {
    if (uploadedFile?.status !== "ready" || busy) return;

    setOperation("downloading");
    setError(null);
    try {
      const { fileName, blob } = await downloadFile(uploadedFile.fileId, { accessToken: token });
      // Локальный URL для Blob позволяет сохранить файл под исходным именем.
      const url = URL.createObjectURL(blob);
      const link = document.createElement("a");
      link.href = url;
      link.download = fileName;
      document.body.append(link);
      link.click();
      link.remove();
      window.setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (error) {
      setError(error instanceof ApiError ? error.message : "Не удалось скачать файл.");
    } finally {
      setOperation(null);
    }
  }

  return (
    <section
      aria-labelledby="file-upload-title"
      className="mb-6 rounded-2xl border border-border bg-card p-5 shadow-sm sm:p-7"
    >
      <h2 id="file-upload-title" className="text-xl font-semibold">Загрузка файла</h2>
      <form className="mt-4 flex flex-col gap-4" onSubmit={handleSubmit}>
        {showDevToken && (
          <label className="grid gap-1">
            <span className="text-sm font-medium">Тестовый JWT</span>
            <input
              className="w-full rounded-lg border border-input bg-background px-3 py-2 text-sm"
              type="password"
              autoComplete="off"
              spellCheck={false}
              placeholder="Вставьте токен без Bearer"
              value={accessToken}
              onChange={(event) => {
                setAccessToken(event.target.value);
                setError(null);
              }}
              disabled={busy}
            />
          </label>
        )}
        <label className="grid gap-1">
          <span className="text-sm font-medium">Назначение</span>
          <select
            className="rounded-lg border border-input bg-background px-3 py-2"
            value={usage}
            onChange={(event) => {
              setUsage(event.target.value as keyof typeof purposes);
              resetUpload();
            }}
            disabled={busy}
          >
            {Object.entries(purposes).map(([value, label]) => (
              <option key={value} value={value}>{label}</option>
            ))}
          </select>
        </label>
        <label className="grid gap-1">
          <span className="text-sm font-medium">Файл</span>
          <input
            className="w-full rounded-lg border border-input px-3 py-2 text-sm file:mr-3 file:font-medium file:text-foreground"
            type="file"
            onChange={(event) => {
              setFile(event.target.files?.[0] ?? null);
              resetUpload();
            }}
            disabled={busy}
            required
          />
        </label>
        <Button type="submit" className="self-start" disabled={!file || busy}>
          {submitLabel}
        </Button>
        {pending && !busy && (
          <Button type="button" variant="outline" className="self-start" onClick={resetUpload}>
            Начать новую загрузку
          </Button>
        )}
        {uploadedFile?.status === "ready" && (
          <>
            <p role="status" className="break-all text-sm">Файл готов (READY). ID {uploadedFile.fileId}</p>
            <Button type="button" variant="outline" className="self-start" onClick={handleDownload} disabled={busy}>
              {operation === "downloading" ? "Скачивание…" : "Скачать файл"}
            </Button>
          </>
        )}
        {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
      </form>
    </section>
  );
}
