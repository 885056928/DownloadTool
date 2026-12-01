import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { checkConnection, sendDownload, sendAutomaticDownload } from "../BrowserExtension/rpc.mjs";
import { recoverBrowserDownload, tryTakeOverDownload } from "../BrowserExtension/automatic-download.mjs";

const key = "Aa".repeat(32);

test("扩展的站点权限仅覆盖本机 RPC", async () => {
    const manifest = JSON.parse(await readFile(new URL("../BrowserExtension/manifest.json", import.meta.url), "utf8"));
    assert.equal(manifest.manifest_version, 3);
    assert.deepEqual(manifest.host_permissions, ["http://127.0.0.1/*"]);
    assert.deepEqual(new Set(manifest.permissions), new Set(["storage", "contextMenus", "alarms"]));
    assert.deepEqual(manifest.optional_permissions, ["downloads"]);
    assert.equal(manifest.content_scripts, undefined);
});

test("自动发送只携带直链及浏览器看到的文件大小", async () => {
    const url = "https://example.test/file.zip?token=%2f";
    await sendAutomaticDownload(url, 48293, key, async (_endpoint, options) => {
        const request = JSON.parse(options.body);
        assert.equal(request.method, "downloadtool.addBrowserDownload");
        assert.deepEqual(request.params, [`token:${key}`, url, 48293]);
        return Response.json({ jsonrpc: "2.0", id: request.id, result: "0123456789abcdef" });
    });
});

const download = {
    id: 7, url: "https://example.test/link", finalUrl: "https://files.example.test/file.zip",
    state: "in_progress", danger: "safe", totalBytes: 48293, incognito: false, paused: false,
};

function browse(automaticDownloads, item = download) {
    const actions = [];
    return {
        actions,
        storage: { local: { get: async () => ({ automaticDownloads, rpcKey: key }) } },
        downloads: {
            search: async () => [{ ...item, paused: true }],
            pause: async () => actions.push("pause"),
            resume: async () => actions.push("resume"),
            cancel: async () => actions.push("cancel"),
        },
        alarms: {
            create: async () => actions.push("watch"),
            clear: async () => actions.push("clear"),
        },
    };
}

test("客户端确认接收后才取消 Edge 原任务", async () => {
    const browser = browse(true);
    const result = await tryTakeOverDownload(download, browser, async (url, bytes, secret) => {
        assert.deepEqual([url, bytes, secret], [download.finalUrl, 48293, key]);
        browser.actions.push("accepted");
    });
    assert.deepEqual(browser.actions, ["watch", "pause", "accepted", "cancel", "clear"]);
    assert.equal(result.ok, true);
});

test("客户端拒绝或不可用时恢复 Edge 原任务", async () => {
    const browser = browse(true);
    const result = await tryTakeOverDownload(download, browser, async () => { throw new Error("RPC unavailable"); });
    assert.deepEqual(browser.actions, ["watch", "pause", "resume", "clear"]);
    assert.equal(result.ok, false);
});

test("默认关闭，并跳过私密、可疑及不完整的下载信息", async () => {
    for (const [enabled, item] of [[undefined, download], [true, { ...download, incognito: true }],
        [true, { ...download, danger: "file" }], [true, { ...download, totalBytes: -1 }],
        [true, { ...download, url: "blob:https://example.test/temp" }]]) {
        const browser = browse(enabled);
        await tryTakeOverDownload(item, browser, () => assert.fail("这种任务应留在浏览器"));
        assert.deepEqual(browser.actions, []);
    }
});

test("后台工作进程中断后，恢复闹钟可放行暂停的原任务", async () => {
    const browser = browse(true);
    await recoverBrowserDownload({ name: "resume-browser-download:7" }, browser);
    assert.deepEqual(browser.actions, ["resume"]);
    const finishedBrowser = browse(true, { ...download, state: "complete" });
    await recoverBrowserDownload({ name: "resume-browser-download:7" }, finishedBrowser);
    assert.deepEqual(finishedBrowser.actions, []);
});

test("通过与客户端兼容的 RPC 测试连接和发送原始链接", async () => {
    const original = "https://example.test/path/../file.zip?token=%2f%3D&part=1+2";
    const calls = [];
    const transport = async (endpoint, options) => {
        assert.equal(endpoint, "http://127.0.0.1:16880/jsonrpc");
        assert.equal(options.method, "POST");
        assert.equal(options.credentials, "omit");
        assert.equal(options.redirect, "error");
        const request = JSON.parse(options.body);
        calls.push(request);
        return Response.json({ jsonrpc: "2.0", id: request.id, result: calls.length === 1
            ? { version: "1.0.0-downloadtool" }
            : "0123456789abcdef" });
    };

    await checkConnection(` ${key} `, transport);
    await sendDownload(original, key, transport);

    assert.deepEqual(calls.map(({ method, params }) => ({ method, params })), [
        { method: "aria2.getVersion", params: [`token:${key}`] },
        { method: "aria2.addUri", params: [`token:${key}`, [original]] },
    ]);
});

test("不发送浏览器专用链接、URL 内嵌凭据或无效密钥", async () => {
    const unexpected = () => assert.fail("无效输入不能发起请求");
    await assert.rejects(sendDownload("blob:https://example.test/temporary", key, unexpected), /HTTP 或 HTTPS/);
    await assert.rejects(sendDownload("https://name:password@example.test/file", key, unexpected), /HTTP 或 HTTPS/);
    await assert.rejects(checkConnection("wrong", unexpected), /64 位/);
});

test("RPC 拒绝、连接失败和无效响应均不会显示为已发送", async () => {
    const reply = (createPayload) => async (_endpoint, options) => Response.json({
        jsonrpc: "2.0", id: JSON.parse(options.body).id, ...createPayload,
    });
    const url = "https://example.test/file.zip";
    await assert.rejects(sendDownload(url, key, reply({ error: { code: 1 } })), /密钥不正确/);
    await assert.rejects(sendDownload(url, key, reply({ result: { ok: true } })), /响应无效/);
    await assert.rejects(checkConnection(key, async () => { throw new TypeError("network error"); }), /启动.*下载工具/);
});
