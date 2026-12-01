import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { checkConnection, sendDownload } from "../BrowserExtension/rpc.mjs";

const key = "Aa".repeat(32);

test("扩展的站点权限仅覆盖本机 RPC", async () => {
    const manifest = JSON.parse(await readFile(new URL("../BrowserExtension/manifest.json", import.meta.url), "utf8"));
    assert.equal(manifest.manifest_version, 3);
    assert.deepEqual(manifest.host_permissions, ["http://127.0.0.1/*"]);
    assert.deepEqual(new Set(manifest.permissions), new Set(["storage", "contextMenus"]));
    assert.equal(manifest.content_scripts, undefined);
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
