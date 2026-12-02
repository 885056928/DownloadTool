(() => {
    if (chrome.extension.inIncognitoContext || globalThis.downloadToolThunderListener) {
        return;
    }
    globalThis.downloadToolThunderListener = true;

    const settingKeys = ["automaticDownloads", "thunderSiteAccess"];
    const settings = {};
    const pending = new Set();
    let retryAddress;

    chrome.storage.local.onChanged.addListener((changes) => {
        for (const key of settingKeys) {
            if (changes[key]) {
                settings[key] = changes[key].newValue;
            }
        }
    });
    chrome.storage.local.get(settingKeys).then((initial) => {
        for (const key of settingKeys) {
            if (!Object.hasOwn(settings, key)) {
                settings[key] = initial[key];
            }
        }
    }).catch(() => {
        // 读取设置失败时保持关闭，交还页面处理。
    });

    window.addEventListener("click", async (event) => {
        if (!settings.automaticDownloads || !settings.thunderSiteAccess || !event.isTrusted ||
            !event.cancelable || event.defaultPrevented || event.button !== 0 ||
            event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) {
            return;
        }

        const link = event.composedPath().find((element) =>
            element instanceof Element && element.matches("a[href], area[href]"));
        const address = link?.getAttribute("href")?.trim();
        if (!address || !/^thunder:\/\/.+/i.test(address) || /[\r\n\t]/.test(address)) {
            return;
        }
        if (retryAddress === address) {
            retryAddress = undefined;
            return;
        }

        // 网页默认动作不能延后取消，先拦住此点击，失败时再把协议交还浏览器。
        event.preventDefault();
        event.stopImmediatePropagation();
        if (pending.has(address)) {
            return;
        }

        pending.add(address);
        try {
            const result = await chrome.runtime.sendMessage({ type: "thunder-click", address });
            if (result?.accepted === true) {
                return;
            }
        } catch {
            // 扩展重新加载或本机服务不可用时也走浏览器的协议处理。
        } finally {
            pending.delete(address);
        }

        // 浏览器可能要求外部协议由新手势启动，允许再次点击同一链接时走原页面行为。
        retryAddress = address;
        window.location.assign(address);
    }, true);
})();
