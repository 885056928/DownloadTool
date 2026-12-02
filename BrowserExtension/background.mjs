import { checkAutomaticDownloadSupport, sendDownload, sendThunderDownload } from "./rpc.mjs";
import { recoverBrowserDownload, tryTakeOverDownload } from "./automatic-download.mjs";
import { thunderPageAccess } from "./thunder-sites.mjs";

const menuId = "send-to-download-tool";
const thunderScriptId = "thunder-link-click";
let thunderSetup = Promise.resolve();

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
chrome.permissions.onAdded.addListener(async ({ permissions, origins }) => {
    if (origins?.length) {
        syncThunderScript(true);
    }
    if (!permissions?.includes("downloads")) {
        return;
    }
    registerAutomaticDownloads();

    // Edge 会在显示授权对话框时关掉扩展面板，由后台完成首次启用。
    try {
        const { rpcKey } = await chrome.storage.local.get("rpcKey");
        await checkAutomaticDownloadSupport(rpcKey);
        await chrome.storage.session.remove("automaticSetupError");
        await chrome.storage.local.set({ automaticDownloads: true });
    } catch (error) {
        await chrome.storage.local.set({ automaticDownloads: false });
        await chrome.storage.session.set({ automaticSetupError: error.message });
    }
});
chrome.permissions.onRemoved.addListener(async ({ permissions, origins }) => {
    if (origins?.length) {
        syncThunderScript();
    }
    if (permissions?.includes("downloads")) {
        await chrome.storage.local.set({ automaticDownloads: false });
    }
});
chrome.runtime.onMessage.addListener((message, sender, respond) => {
    if (message?.type !== "thunder-click" || sender.id !== chrome.runtime.id ||
        !sender.tab || sender.tab.incognito || !/^https?:\/\//i.test(sender.url ?? "")) {
        return false;
    }

    handleThunderClick(message.address).then((status) => {
        respond({ accepted: status.ok });
        if (status.message) {
            showDownloadStatus(status).catch(() => console.warn("无法显示迅雷任务发送状态。"));
        }
    });
    return true;
});
chrome.alarms.onAlarm.addListener((alarm) => recoverBrowserDownload(alarm, chrome).catch(() => {
    console.warn("无法恢复暂停的浏览器下载。");
}));
registerAutomaticDownloads();
syncThunderScript();

function syncThunderScript(injectActiveTab = false) {
    thunderSetup = thunderSetup.then(async () => {
        const allowed = await chrome.permissions.contains(thunderPageAccess);
        if (!allowed) {
            // 已打开网页上的脚本也需要立即停用。
            await chrome.storage.local.set({ thunderSiteAccess: false });
        }
        const [registered] = await chrome.scripting.getRegisteredContentScripts({ ids: [thunderScriptId] });
        if (allowed && !registered) {
            await chrome.scripting.registerContentScripts([{
                id: thunderScriptId, matches: thunderPageAccess.origins, js: ["thunder-click.js"],
                runAt: "document_start", allFrames: true,
            }]);
        } else if (!allowed && registered) {
            await chrome.scripting.unregisterContentScripts({ ids: [thunderScriptId] });
        }
        if (allowed) {
            await chrome.storage.local.set({ thunderSiteAccess: true });
        }
        if (allowed && injectActiveTab) {
            const [tab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
            if (tab?.id !== undefined && !tab.incognito) {
                await chrome.scripting.executeScript({
                    target: { tabId: tab.id, allFrames: true }, files: ["thunder-click.js"],
                }).catch(() => {
                    // 扩展管理页等受保护标签不允许注入，后续普通网页仍会自动安装脚本。
                });
            }
        }
    }).catch(() => console.warn("无法同步迅雷网页接管权限。"));
}

async function handleThunderClick(address) {
    try {
        const { automaticDownloads, rpcKey } = await chrome.storage.local.get(["automaticDownloads", "rpcKey"]);
        if (automaticDownloads !== true || !await chrome.permissions.contains(thunderPageAccess)) {
            return { ok: false };
        }

        await sendThunderDownload(address, rpcKey);
        return { ok: true, message: "迅雷任务已发送。进度和结果请在客户端查看。" };
    } catch (error) {
        return { ok: false, message: error.message };
    }
}

function registerAutomaticDownloads() {
    const onCreated = chrome.downloads?.onCreated;
    if (onCreated && !onCreated.hasListener(handleBrowserDownload)) {
        onCreated.addListener(handleBrowserDownload);
    }
}

async function handleBrowserDownload(item) {
    try {
        const status = await tryTakeOverDownload(item, chrome);
        if (status) {
            await showDownloadStatus(status);
        }
    } catch {
        console.warn("自动接管下载时出现异常。");
    }
}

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

    await showDownloadStatus(status);
}

async function showDownloadStatus(status) {
    // 只保存提示文字，避免把带签名的链接写入浏览器存储。
    await chrome.storage.session.set({ lastSend: status });
    await chrome.action.setBadgeBackgroundColor({ color: status.ok ? "#086a60" : "#a13524" });
    await chrome.action.setBadgeText({ text: status.ok ? "OK" : "!" });
}
