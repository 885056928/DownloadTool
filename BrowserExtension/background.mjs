import { sendDownload } from "./rpc.mjs";

const menuId = "send-to-download-tool";

chrome.runtime.onInstalled.addListener(async () => {
    try {
        await chrome.contextMenus.removeAll();
        chrome.contextMenus.create({
            id: menuId,
            title: "使用下载工具下载",
            contexts: ["link", "image", "audio", "video"],
            targetUrlPatterns: ["http://*/*", "https://*/*"],
        }, () => {
            if (chrome.runtime.lastError) {
                console.warn("无法创建下载工具右键菜单。");
            }
        });
    } catch {
        console.warn("无法更新下载工具右键菜单。");
    }
});

chrome.contextMenus.onClicked.addListener(handleContextMenuClick);

export async function handleContextMenuClick(info) {
    if (info.menuItemId !== menuId) {
        return;
    }

    let status;
    try {
        const { rpcKey } = await chrome.storage.local.get("rpcKey");
        await sendDownload(info.linkUrl ?? info.srcUrl, rpcKey);
        status = { ok: true, message: "任务已发送。进度和结果请在客户端查看。" };
    } catch (error) {
        status = { ok: false, message: error.message };
    }

    // 只保存提示文字，避免把带签名的链接写入浏览器存储。
    await chrome.storage.session.set({ lastSend: status });
    await chrome.action.setBadgeBackgroundColor({ color: status.ok ? "#086a60" : "#a13524" });
    await chrome.action.setBadgeText({ text: status.ok ? "OK" : "!" });
}
