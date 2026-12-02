export const endpoint = "http://127.0.0.1:16880/jsonrpc";

export async function checkConnection(key, transport = fetch) {
    const result = await callClient("aria2.getVersion", key, [], transport);
    if (typeof result?.version !== "string" || !result.version.endsWith("-downloadtool")) {
        throw new Error("本机响应无效，请确认端口 16880 由下载工具使用。");
    }
    return result;
}

export async function checkAutomaticDownloadSupport(key) {
    const { enabledFeatures } = await checkConnection(key);
    if (!Array.isArray(enabledFeatures) || !enabledFeatures.includes("BrowserAutoHandoff")) {
        throw new Error("请启动支持自动接管的新版桌面客户端。");
    }
}

export async function sendDownload(value, key, transport = fetch) {
    const address = validateAddress(value);
    await submitDownload("aria2.addUri", key, [[address]], transport);
}

export async function sendThunderDownload(address, key, transport = fetch) {
    if (typeof address !== "string" || !/^thunder:\/\/.+/i.test(address) || /[\r\n\t]/.test(address)) {
        throw new Error("请选择有效的迅雷链接。");
    }

    await submitDownload("downloadtool.addThunderDownload", key, [address], transport);
}

export async function sendAutomaticDownload(value, bytes, key, transport = fetch) {
    const address = validateAddress(value);
    if (!Number.isSafeInteger(bytes) || bytes <= 0) {
        throw new Error("自动接管需要已知的文件大小。");
    }
    await submitDownload("downloadtool.addBrowserDownload", key, [address, bytes], transport);
}

function validateAddress(value) {
    const address = typeof value === "string" ? value.trim() : "";
    const parsed = URL.parse(address);
    if (!parsed || !/^https?:\/\//i.test(address) || parsed.username || parsed.password || /[\r\n\t]/.test(address)) {
        throw new Error("请选择可直接访问的 HTTP 或 HTTPS 链接。");
    }

    // 保留浏览器给出的链接原文，避免重写签名参数。
    return address;
}

async function submitDownload(method, key, parameters, transport) {
    const result = await callClient(method, key, parameters, transport);
    if (typeof result !== "string" || result.length === 0) {
        throw new Error("本机响应无效，未确认任务已接收。");
    }
}

async function callClient(method, key, parameters, transport) {
    const secret = typeof key === "string" ? key.trim() : "";
    if (!secret) {
        throw new Error("请先在扩展面板中配置 RPC 密钥。");
    }
    if (!/^[a-f0-9]{64}$/i.test(secret)) {
        throw new Error("请粘贴客户端复制的 64 位 RPC 密钥。");
    }

    const id = crypto.randomUUID();
    let response;
    try {
        // 固定本机地址，遇到重定向也不向其他地址发送密钥。
        response = await transport(endpoint, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ jsonrpc: "2.0", id, method, params: [`token:${secret}`, ...parameters] }),
            credentials: "omit",
            redirect: "error",
            cache: "no-store",
            signal: AbortSignal.timeout(6000),
        });
    } catch {
        throw new Error("无法连接本机。请先启动下载工具，并确认本机服务已就绪。");
    }
    if (!response.ok) {
        throw new Error(`本机服务返回 HTTP ${response.status}，请检查客户端。`);
    }

    const reply = await response.json().catch(() => null);
    if (reply?.jsonrpc !== "2.0" || reply.id !== id) {
        throw new Error("本机响应无效，请检查客户端。");
    }
    if (reply.error?.code === 1) {
        throw new Error("RPC 密钥不正确，请从客户端重新复制。");
    }
    if (reply.error?.code === -32601 && method === "downloadtool.addThunderDownload") {
        throw new Error("请启动 v1.1.2 或更新的桌面客户端以接管迅雷链接。");
    }
    if (reply.error) {
        throw new Error("客户端拒绝了请求，请检查链接或客户端状态。");
    }
    return reply.result;
}
