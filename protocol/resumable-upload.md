# M1 Windows resumable upload API

This contract describes HarmonyOS-to-Windows upload. Persistent pairing, device revocation, and Windows-to-HarmonyOS transfer are outside this slice.

## Enable the routes

`ProbeHost.BuildForPairing` accepts the bearer credential issued by [session pairing](README.md#m1-会话配对). It isolates partial uploads by host session so a previous device does not block a new one. The diagnostic host leaves upload routes disabled unless a caller explicitly supplies both a bearer token and a storage root, as in local integration tests.

Partial files are stored under `sessions/<session>/uploads/` with session pairing, or `uploads/` with a fixed test token. Verified files are moved into the shared `inbox/` on the same volume. The server generates all upload IDs and filesystem paths. WinUI uses `%USERPROFILE%\Downloads\HongChuangLink\inbox` and reads completed files into its actual-receive list.

## Requests

Every route requires `Authorization: Bearer <credential>`.

| Method and path | Request | Result |
| --- | --- | --- |
| `POST /v1/uploads` | JSON metadata | `201` for a new upload, `200` for an idempotent retry |
| `GET /v1/uploads/{uploadId}` | None | Current committed status |
| `PUT /v1/uploads/{uploadId}/chunks/{offset}` | One `application/octet-stream` chunk | Status with the new committed offset |
| `POST /v1/uploads/{uploadId}/complete` | None | Completed status after SHA-256 verification |
| `DELETE /v1/uploads/{uploadId}` | None | Cancelled status |

Create metadata uses the JSON fields `requestId`, `fileName`, `size`, and `sha256`. IDs are unpadded Base64URL encodings of 16 random bytes. SHA-256 is 64 lowercase hexadecimal characters. File names are single Windows-safe names without path separators.

The maximum file size is 8 GiB. The server selects a chunk size of 1, 2, or 4 MiB. Every chunk must match the current `committedOffset` and expected length. The client can query status after a conflict or a lost response to determine whether the last chunk committed.

## Status and errors

Status JSON uses camel-case fields. `uploadId`, `state`, `committedOffset`, `chunkSize`, and `fileName` are always present. `fileName` is a string for a completed upload and `null` for other states.

States are `receiving`, `completed`, `cancelled`, and `failed`. The committed offset is durable and either equals the file size or aligns with the negotiated chunk size.

| HTTP status | Error codes |
| --- | --- |
| `400` | `invalid_json`, `invalid_request_id`, `invalid_filename`, `invalid_size`, `invalid_sha256`, `invalid_offset` |
| `401` | `unauthorized` |
| `404` | `upload_not_found` |
| `409` | `upload_in_progress`, `upload_request_conflict`, `offset_conflict`, `upload_state_conflict`, `upload_incomplete`, `upload_completed` |
| `422` | `integrity_check_failed` |
| `507` | `insufficient_storage` |
| `500` | `storage_write_failed` |

## Recovery behavior

Each chunk body is read and validated outside the store lock, so a slow client cannot block status queries, cancel, or other upload metadata operations. The data stream and a running SHA-256 digest are kept open across chunks; the lock is only held while verifying the offset, writing the buffered chunk, and persisting metadata.

Durability is established in this order: the chunk is written at its offset, then, when a commit is due, the data stream is flushed with `Flush(true)` (flushing buffered OS data to disk). By default a commit happens on every chunk, so the reported `committedOffset` is durable. A host may configure a larger commit interval to trade durability for throughput; between commit boundaries the reported `committedOffset` may be ahead of the last durable offset, and those uncommitted bytes are lost on power failure and truncated by startup recovery. After a successful data flush, `meta.json.tmp` is written with `FileOptions.WriteThrough` and `Flush(true)`, and then atomically renamed over `meta.json`. Windows user-mode APIs do not expose a separate POSIX `fsync(dirfd)` on the parent directory, so power-cut atomicity of that directory rename relies on the NTFS journal rather than an explicit directory flush; after a crash the metadata file is therefore either the old or the new version, never a partial write.

Startup recovery first deletes any leftover `meta.json.tmp` files from an interrupted metadata write, then discards orphan directories whose name is not a valid upload ID and whose metadata is missing, unparsable, or fails validation (so corrupted directories cannot leak disk space indefinitely). For surviving uploads it truncates uncommitted tail bytes back to the last persisted offset and discards a persisted offset that is not chunk-aligned. Complete verifies the full SHA-256 (from the running digest when available, otherwise by re-reading the part file) and atomically moves the part file into `inbox/`. Idempotent completion recovery and restart checks confirm that an `inbox/` file already exists, has the expected length, and matches the expected SHA-256 before treating the upload as completed. Repeating create with the same `requestId` and metadata returns the existing upload.

The fixed-token backend tests exercise recovery while reusing the same storage root. Restarting a product pairing host invalidates the previous credential and does not resume its partial uploads. See the [roadmap](../docs/roadmap.md#m1-配对与上传联调进度) for separate Windows, emulator, USB device, and WLAN device verification results.
