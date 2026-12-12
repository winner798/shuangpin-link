#pragma once

// Client handles only. A single deadline covers the request and both response
// frames. Never resend an ambiguous key stroke on a different connection.
static BOOL LinkTransfer(HANDLE pipe, bool writing, void* bytes, DWORD size,
                         DWORD* transferred, ULONGLONG deadline) {
  // The server shares _Receive but owns synchronous pipe handles.
  if (!deadline) {
    return writing ? WriteFile(pipe, bytes, size, transferred, nullptr)
                   : ReadFile(pipe, bytes, size, transferred, nullptr);
  }
  OVERLAPPED op{};
  op.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
  if (!op.hEvent) return FALSE;
  BOOL ok = writing ? WriteFile(pipe, bytes, size, transferred, &op)
                    : ReadFile(pipe, bytes, size, transferred, &op);
  DWORD error = ok ? ERROR_SUCCESS : GetLastError();
  if (error == ERROR_IO_PENDING) {
    const auto now = GetTickCount64();
    DWORD remaining = now < deadline ? static_cast<DWORD>(deadline - now) : 0;
    if (WaitForSingleObject(op.hEvent, remaining) == WAIT_OBJECT_0) {
      ok = GetOverlappedResult(pipe, &op, transferred, FALSE);
      error = ok ? ERROR_SUCCESS : GetLastError();
    } else {
      CancelIoEx(pipe, &op);
      // Drain kernel completion before releasing the OVERLAPPED and buffer.
      GetOverlappedResult(pipe, &op, transferred, TRUE);
      error = ERROR_SEM_TIMEOUT;
    }
  }
  CloseHandle(op.hEvent);
  SetLastError(error);
  return ok;
}
