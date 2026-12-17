export function fileUploadFetch(
  file: File,
  onProgress: (percent: number | null) => void,
): typeof fetch {
  return async (input, init) => {
    const request = input instanceof Request && !init ? input : new Request(input, init);
    if (request.signal.aborted) throw new DOMException("Upload aborted.", "AbortError");

    return new Promise<Response>((resolve, reject) => {
      const xhr = new XMLHttpRequest();
      xhr.open(request.method, request.url);
      xhr.withCredentials = request.credentials === "include";
      xhr.responseType = "blob";
      request.headers.forEach((value, name) => {
        if (name !== "content-type") xhr.setRequestHeader(name, value);
      });

      onProgress(null);
      xhr.upload.onprogress = ({lengthComputable, loaded, total}) => {
        if (lengthComputable && total > 0) onProgress(Math.floor((loaded / total) * 100));
      };
      xhr.upload.onload = () => onProgress(100);
      xhr.onload = () => {
        const headers = new Headers();
        for (const line of xhr.getAllResponseHeaders().trim().split(/\r?\n/)) {
          const separator = line.indexOf(":");
          if (separator > 0)
            headers.append(line.slice(0, separator), line.slice(separator + 1).trim());
        }
        const body = [204, 205, 304].includes(xhr.status) ? null : xhr.response;
        resolve(new Response(body, {status: xhr.status, statusText: xhr.statusText, headers}));
      };
      xhr.onerror = () => reject(new TypeError("Network request failed."));
      xhr.onabort = () => reject(new DOMException("Upload aborted.", "AbortError"));

      const abort = () => xhr.abort();
      const cleanup = () => request.signal.removeEventListener("abort", abort);
      xhr.onloadend = cleanup;
      request.signal.addEventListener("abort", abort);

      // Rebuild this single-file multipart body without buffering a serialized Request.
      const body = new FormData();
      body.append("file", file);
      try {
        xhr.send(body);
      } catch (error) {
        cleanup();
        reject(error);
      }
    });
  };
}
