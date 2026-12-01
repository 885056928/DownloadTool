import { checkConnection } from "./rpc.mjs";

const form = document.querySelector("#settings");
const keyInput = document.querySelector("#rpc-key");
const connect = document.querySelector("#connect");
const connectionStatus = document.querySelector("#connection-status");
const lastSend = document.querySelector("#last-send");

let storedKey;

try {
    ({ rpcKey: storedKey } = await chrome.storage.local.get("rpcKey"));
    updatePlaceholder();
    chrome.storage.session.onChanged.addListener((changes) => {
        if (changes.lastSend) {
            showStatus(lastSend, changes.lastSend.newValue);
        }
    });
    showStatus(lastSend, (await chrome.storage.session.get("lastSend")).lastSend);
    connect.disabled = false;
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

function updatePlaceholder() {
    keyInput.placeholder = storedKey ? "已保存，输入新密钥可更换" : "粘贴客户端复制的密钥";
}

function showStatus(element, status) {
    element.hidden = !status;
    element.textContent = status?.message ?? "";
    element.classList.toggle("error", status?.ok === false);
}
