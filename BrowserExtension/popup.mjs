import { checkAutomaticDownloadSupport, checkConnection } from "./rpc.mjs";
import { thunderPageAccess } from "./thunder-sites.mjs";

const form = document.querySelector("#settings");
const keyInput = document.querySelector("#rpc-key");
const connect = document.querySelector("#connect");
const connectionStatus = document.querySelector("#connection-status");
const lastSend = document.querySelector("#last-send");
const automatic = document.querySelector("#automatic-downloads");
const automaticStatus = document.querySelector("#automatic-status");
const allowThunderPages = document.querySelector("#allow-thunder-pages");
const thunderStatus = document.querySelector("#thunder-status");

let storedKey;
let hasDownloadPermission;
let hasThunderPageAccess;

try {
    const settings = await chrome.storage.local.get(["rpcKey", "automaticDownloads"]);
    storedKey = settings.rpcKey;
    hasDownloadPermission = await chrome.permissions.contains({ permissions: ["downloads"] });
    hasThunderPageAccess = await chrome.permissions.contains(thunderPageAccess);
    automatic.checked = settings.automaticDownloads === true && hasDownloadPermission;
    updatePlaceholder();
    updateThunderPermission();
    chrome.storage.local.onChanged.addListener((changes) => {
        if (changes.automaticDownloads) {
            automatic.checked = changes.automaticDownloads.newValue === true;
            updateThunderPermission();
        }
    });
    chrome.storage.session.onChanged.addListener((changes) => {
        if (changes.lastSend) {
            showStatus(lastSend, changes.lastSend.newValue);
        }
        if (changes.automaticSetupError) {
            showAutomaticSetupError(changes.automaticSetupError.newValue);
        }
    });
    const session = await chrome.storage.session.get(["lastSend", "automaticSetupError"]);
    showStatus(lastSend, session.lastSend);
    showAutomaticSetupError(session.automaticSetupError);
    connect.disabled = false;
    automatic.disabled = false;
} catch {
    showStatus(connectionStatus, { ok: false, message: "无法读取扩展设置，请重新打开面板。" });
}

form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const key = keyInput.value.trim() || storedKey;
    connect.disabled = true;
    showStatus(connectionStatus, { ok: true, message: "正在连接客户端…" });
    try {
        await checkConnection(key);
        if (key !== storedKey) {
            await chrome.storage.local.set({ rpcKey: key });
        }
        storedKey = key;
        keyInput.value = "";
        updatePlaceholder();
        showStatus(connectionStatus, { ok: true, message: "连接成功，密钥已保存。" });
    } catch (error) {
        showStatus(connectionStatus, { ok: false, message: error.message });
    } finally {
        connect.disabled = false;
    }
});

automatic.addEventListener("change", async () => {
    const enabled = automatic.checked;
    automatic.disabled = true;
    showStatus(automaticStatus);
    try {
        if (enabled) {
            if (!storedKey) {
                throw new Error("请先测试并保存 RPC 密钥。");
            }
            if (!hasDownloadPermission) {
                // 首次授权可能关闭面板，后台会收到授权事件并保存开关状态。
                hasDownloadPermission = await chrome.permissions.request({ permissions: ["downloads"] });
                if (!hasDownloadPermission) {
                    throw new Error("需要浏览器的下载管理权限才能开启。");
                }
                return;
            }
            await checkAutomaticDownloadSupport(storedKey);
        }
        await chrome.storage.session.remove("automaticSetupError");
        await chrome.storage.local.set({ automaticDownloads: enabled });
    } catch (error) {
        automatic.checked = !enabled;
        showStatus(automaticStatus, { ok: false, message: error.message });
    } finally {
        automatic.disabled = false;
        updateThunderPermission();
    }
});

allowThunderPages.addEventListener("click", async () => {
    allowThunderPages.disabled = true;
    try {
        hasThunderPageAccess = await chrome.permissions.request(thunderPageAccess);
        updateThunderPermission();
        if (!hasThunderPageAccess) {
            showStatus(thunderStatus, { ok: false, message: "接管迅雷链接需要网页访问权限。" });
        }
    } catch {
        showStatus(thunderStatus, { ok: false, message: "无法申请网页访问权限，请重试。" });
    } finally {
        allowThunderPages.disabled = false;
    }
});

function updateThunderPermission() {
    allowThunderPages.hidden = !automatic.checked || hasThunderPageAccess;
    showStatus(thunderStatus, automatic.checked && hasThunderPageAccess
        ? { ok: true, message: "可接管网页迅雷链接，需要 v1.1.2 或更新的客户端。" }
        : null);
}

function showAutomaticSetupError(message) {
    showStatus(automaticStatus, message ? { ok: false, message } : null);
}

function updatePlaceholder() {
    keyInput.placeholder = storedKey ? "已保存，输入新密钥可更换" : "粘贴客户端复制的密钥";
}

function showStatus(element, status) {
    element.hidden = !status;
    element.textContent = status?.message ?? "";
    element.classList.toggle("error", status?.ok === false);
}
