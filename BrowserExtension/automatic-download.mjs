import { sendAutomaticDownload } from "./rpc.mjs";

const recoveryPrefix = "resume-browser-download:";

export async function tryTakeOverDownload(item, browser, send = sendAutomaticDownload) {
    if (item.paused || !isEligible(item)) {
        return;
    }
    const { automaticDownloads, rpcKey } = await browser.storage.local.get(["automaticDownloads", "rpcKey"]);
    if (automaticDownloads !== true || !rpcKey) {
        return;
    }

    const recoveryAlarm = recoveryPrefix + item.id;
    // 在暂停前安排恢复，服务工作进程中断后也能继续浏览器的任务。
    await browser.alarms.create(recoveryAlarm, { delayInMinutes: 0.5 });
    let keepRecovery = false;
    try {
        try {
            await browser.downloads.pause(item.id);
        } catch {
            // 小文件可能已经下完，或者被用户取消。
            return;
        }

        try {
            const [paused] = await browser.downloads.search({ id: item.id });
            if (!paused?.paused || !isEligible(paused)) {
                throw new Error("浏览器下载状态已变化。");
            }
            await send(paused.finalUrl || paused.url, paused.totalBytes, rpcKey);
            // 确认客户端已经入队后，浏览器才放弃原任务。
            await browser.downloads.cancel(item.id);
            return { ok: true, message: "已自动交给桌面客户端下载。" };
        } catch {
            try {
                await browser.downloads.resume(item.id);
                return { ok: false, message: "客户端未能接管，已恢复浏览器下载。" };
            } catch {
                keepRecovery = true;
                return { ok: false, message: "交接未完成，请在浏览器下载列表查看原任务。" };
            }
        }
    } finally {
        if (!keepRecovery) {
            await browser.alarms.clear(recoveryAlarm);
        }
    }
}

export async function recoverBrowserDownload(alarm, browser) {
    if (!alarm.name.startsWith(recoveryPrefix) || !browser.downloads) {
        return;
    }
    const id = Number(alarm.name.slice(recoveryPrefix.length));
    if (!Number.isSafeInteger(id) || id < 0) {
        return;
    }
    const [item] = await browser.downloads.search({ id });
    if (item?.state === "in_progress" && item.paused) {
        await browser.downloads.resume(id);
    }
}

function isEligible(item) {
    return !item.incognito && !item.byExtensionId && item.state === "in_progress" && item.danger === "safe" &&
        Number.isSafeInteger(item.totalBytes) && item.totalBytes > 0 &&
        /^https?:\/\//i.test(item.url) && /^https?:\/\//i.test(item.finalUrl || item.url);
}
