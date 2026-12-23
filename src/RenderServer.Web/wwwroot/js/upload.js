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
