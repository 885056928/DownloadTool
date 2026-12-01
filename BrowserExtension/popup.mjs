import { checkAutomaticDownloadSupport, checkConnection } from "./rpc.mjs";

const form = document.querySelector("#settings");
const keyInput = document.querySelector("#rpc-key");
const connect = document.querySelector("#connect");
const connectionStatus = document.querySelector("#connection-status");
const lastSend = document.querySelector("#last-send");
const automatic = document.querySelector("#automatic-downloads");
const automaticStatus = document.querySelector("#automatic-status");

let storedKey;
let hasDownloadPermission;

try {
    const settings = await chrome.storage.local.get(["rpcKey", "automaticDownloads"]);
    storedKey = settings.rpcKey;
    hasDownloadPermission = await chrome.permissions.contains({ permissions: ["downloads"] });
    automatic.checked = settings.automaticDownloads === true && hasDownloadPermission;
    updatePlaceholder();
    chrome.storage.local.onChanged.addListener((changes) => {
        if (changes.automaticDownloads) {
            automatic.checked = changes.automaticDownloads.newValue === true;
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
    }
});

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
