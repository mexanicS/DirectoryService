import assert from "node:assert/strict";
import { test } from "node:test";
import { confirmFileUpload, downloadFile, uploadFileContent } from "../src/features/upload-file/api/upload-file";
import { ApiError } from "../src/shared/api/api-error";

const file = new File(["test"], "test.txt", { type: "text/plain" });
const destination = { kind: "DOCUMENT", usageType: "ATTACHMENT", draftId: "draft-id" } as const;
const fileId = "6a0ad12b-6e16-4263-aaf4-972eadde8f44";
const uploadUrl = "https://storage.example/files/originals/example";
const requiredHeaders = { "Content-Type": "text/plain", "If-None-Match": "*" };
const initiation = {
  fileId,
  status: "UPLOADING",
  upload: { url: uploadUrl, method: "PUT", requiredHeaders },
};

function ok(result: unknown) {
  return Response.json({ result, isError: false });
}

function failure(status: number, code: string, type = 3) {
  return Response.json({ isError: true, errorList: [{ code, message: code, type }] }, { status });
}

test("confirms the upload only after PUT and sends the token only to File Service", async (t) => {
  const fetch = t.mock.method(globalThis, "fetch", async (...[input]: Parameters<typeof globalThis.fetch>) => {
    if (input === "/api/files/uploads") return ok(initiation);
    if (input === uploadUrl) return new Response(null, { status: 200 });
    return ok({ fileId, status: "READY" });
  });

  const options = { accessToken: "test-token" };
  assert.equal(await uploadFileContent(file, destination, options), fileId);
  assert.equal(fetch.mock.callCount(), 2);
  await confirmFileUpload(fileId, options);
  const calls = fetch.mock.calls.map(({ arguments: args }) => args);
  assert.deepEqual(calls.map(([url, init]) => [url, init?.method]), [
    ["/api/files/uploads", "POST"],
    [uploadUrl, "PUT"],
    [`/api/files/${fileId}/complete`, "POST"],
  ]);
  const [, start] = calls[0];
  const [, put] = calls[1];
  const [, complete] = calls[2];
  assert.equal(new Headers(start?.headers).get("Authorization"), "Bearer test-token");
  assert.equal(put?.body, file);
  assert.deepEqual(put?.headers, requiredHeaders);
  assert.equal(new Headers(complete?.headers).get("Authorization"), "Bearer test-token");
  assert.equal(new Headers(complete?.headers).has("Content-Type"), false);
  assert.equal(complete?.body, undefined);
});

test("does not return a file ID as uploaded if MinIO rejects the PUT", async (t) => {
  const fetch = t.mock.method(globalThis, "fetch", async (input: RequestInfo | URL) =>
    input === "/api/files/uploads" ? ok(initiation) : new Response(null, { status: 412 }),
  );

  await assert.rejects(uploadFileContent(file, destination), { status: 412 });
  assert.equal(fetch.mock.callCount(), 2);
});

test("does not report success when File Service rejects completion", async (t) => {
  const fetch = t.mock.method(globalThis, "fetch", async () => failure(409, "file.upload.not_found"));

  await assert.rejects(confirmFileUpload(fileId), (error: unknown) => {
    assert.ok(error instanceof ApiError);
    assert.equal(error.status, 409);
    assert.equal(error.errors[0].code, "file.upload.not_found");
    return true;
  });
  assert.equal(fetch.mock.callCount(), 1);
});

test("retries confirmation using the same file ID after a temporary failure", async (t) => {
  let confirmations = 0;
  const fetch = t.mock.method(globalThis, "fetch", async (...[input]: Parameters<typeof globalThis.fetch>) => {
    if (input === "/api/files/uploads") return ok(initiation);
    if (input === uploadUrl) return new Response(null, { status: 200 });
    if (++confirmations === 1) return failure(503, "storage.unavailable", 2);
    return ok({ fileId, status: "READY" });
  });

  const uploadedId = await uploadFileContent(file, destination);
  await assert.rejects(confirmFileUpload(uploadedId), { status: 503 });
  await confirmFileUpload(uploadedId);
  assert.deepEqual(fetch.mock.calls.map(({ arguments: [url] }) => url), [
    "/api/files/uploads", uploadUrl, `/api/files/${fileId}/complete`, `/api/files/${fileId}/complete`,
  ]);
});

test("checks READY with GET when another confirmation may have succeeded", async (t) => {
  for (const code of ["file.invalid_transition", "file.concurrent_update"]) {
    await t.test(code, async (subtest) => {
      const fetch = subtest.mock.method(globalThis, "fetch", async (...[, init]: Parameters<typeof globalThis.fetch>) =>
        init?.method === "POST" ? failure(409, code) : ok({ fileId, status: "READY" }),
      );

      await confirmFileUpload(fileId);
      assert.deepEqual(fetch.mock.calls.map(({ arguments: [url, init] }) => [url, init?.method]), [
        [`/api/files/${fileId}/complete`, "POST"], [`/api/files/${fileId}`, "GET"],
      ]);
    });
  }
});

test("downloads bytes from the signed link and sends the token only to File Service", async (t) => {
  const fileApi = `/api/files/${fileId}`;
  const signedUrl = "https://storage.example/files/originals/example?signature=get";
  const bytes = new Uint8Array([0, 7, 255]);
  const fetch = t.mock.method(globalThis, "fetch", async (...[input]: Parameters<typeof globalThis.fetch>) =>
    input === fileApi ? ok({
      fileId,
      status: "READY",
      metadata: { fileName: "данные.txt" },
      content: { url: signedUrl, method: "GET", requiredHeaders: {} },
    }) : new Response(bytes),
  );

  const result = await downloadFile(fileId, { accessToken: "test-token" });
  assert.equal(result.fileName, "данные.txt");
  assert.deepEqual(new Uint8Array(await result.blob.arrayBuffer()), bytes);
  const calls = fetch.mock.calls.map(({ arguments: args }) => args);
  assert.deepEqual(calls.map(([url, init]) => [url, init?.method]), [[fileApi, "GET"], [signedUrl, "GET"]]);
  assert.equal(new Headers(calls[0][1]?.headers).get("Authorization"), "Bearer test-token");
  assert.equal(new Headers(calls[1][1]?.headers).has("Authorization"), false);
  assert.equal(calls[1][1]?.credentials, "omit");
});
