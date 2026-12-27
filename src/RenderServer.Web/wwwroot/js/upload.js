window.renderServerUpload = {
    _activeUploads: {},

    startUpload: function (jobId, inputElementId, entryBlend, antiforgeryToken, dotNetHelper) {
        const input = document.getElementById(inputElementId);
        if (!input || !input.files || input.files.length === 0) {
            dotNetHelper.invokeMethodAsync("OnUploadFailed", "Bitte zuerst eine .blend- oder .zip-Datei auswählen.");
            return;
        }

        const file = input.files[0];
        const params = new URLSearchParams();
        params.set("fileName", file.name);
        if (entryBlend) {
            params.set("entryBlend", entryBlend);
        }

        const xhr = new XMLHttpRequest();
        this._activeUploads[jobId] = xhr;

        xhr.open("PUT", `/dashboard/jobs/${jobId}/scene?${params.toString()}`, true);
        xhr.setRequestHeader("RequestVerificationToken", antiforgeryToken);
        xhr.setRequestHeader("X-File-Name", encodeURIComponent(file.name));

        xhr.upload.onprogress = function (e) {
            if (e.lengthComputable && dotNetHelper) {
                const pct = Math.round((e.loaded / e.total) * 100);
                dotNetHelper.invokeMethodAsync("OnUploadProgress", pct, e.loaded, e.total);
            }
        };

        xhr.onload = () => {
            delete this._activeUploads[jobId];
            if (xhr.status >= 200 && xhr.status < 300) {
                try {
                    const parsed = JSON.parse(xhr.responseText);
                    dotNetHelper.invokeMethodAsync("OnUploadCompleted", parsed);
                } catch {
                    dotNetHelper.invokeMethodAsync("OnUploadFailed", "Antwort des Servers konnte nicht gelesen werden.");
                }
            } else {
                let message = `Upload fehlgeschlagen (HTTP ${xhr.status}).`;
                try {
                    const problem = JSON.parse(xhr.responseText);
                    if (problem && problem.detail) {
                        message = problem.detail;
                    }
                } catch { }
                dotNetHelper.invokeMethodAsync("OnUploadFailed", message);
            }
        };

        xhr.onerror = () => {
            delete this._activeUploads[jobId];
            dotNetHelper.invokeMethodAsync("OnUploadFailed", "Netzwerkfehler beim Hochladen der Datei.");
        };

        xhr.onabort = () => {
            delete this._activeUploads[jobId];
            dotNetHelper.invokeMethodAsync("OnUploadFailed", "Upload wurde abgebrochen.");
        };

        xhr.send(file);
    },

    cancelUpload: function (jobId) {
        const xhr = this._activeUploads[jobId];
        if (xhr) {
            xhr.abort();
            delete this._activeUploads[jobId];
        }
    }
};

window.renderServerGallery = {
    _observers: {},
    _nextId: 1,

    observe: function (element, dotNetHelper) {
        if (!element || !dotNetHelper) {
            return 0;
        }

        const id = this._nextId++;
        let lastCols = 0;
        let debounceTimer = null;

        const measure = () => {
            if (!element.isConnected) {
                return;
            }

            const style = window.getComputedStyle(element);
            const tracks = style.gridTemplateColumns
                ? style.gridTemplateColumns.trim().split(/\s+/).filter(Boolean)
                : [];
            let cols = tracks.length;
            if (!cols || cols < 1) {
                const gap = parseFloat(style.columnGap) || 14;
                cols = Math.max(1, Math.floor((element.clientWidth + gap) / (200 + gap)));
            }

            if (cols !== lastCols) {
                lastCols = cols;
                dotNetHelper.invokeMethodAsync("OnGalleryColumnsChanged", cols).catch(() => {});
            }
        };

        const scheduleMeasure = () => {
            if (debounceTimer) {
                clearTimeout(debounceTimer);
            }
            debounceTimer = setTimeout(measure, 80);
        };

        const ro = typeof ResizeObserver !== "undefined" ? new ResizeObserver(scheduleMeasure) : null;
        if (ro) {
            ro.observe(element);
        }
        window.addEventListener("resize", scheduleMeasure);
        measure();

        this._observers[id] = { ro, scheduleMeasure, getTimer: () => debounceTimer };
        return id;
    },

    unobserve: function (id) {
        const entry = this._observers[id];
        if (!entry) {
            return;
        }
        if (entry.ro) {
            entry.ro.disconnect();
        }
        window.removeEventListener("resize", entry.scheduleMeasure);
        const timer = entry.getTimer();
        if (timer) {
            clearTimeout(timer);
        }
        delete this._observers[id];
    }
};
