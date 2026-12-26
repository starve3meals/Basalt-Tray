import assert from "node:assert/strict"
import { mkdtempSync, mkdirSync, writeFileSync, rmSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { test } from "node:test"
import plugin from "../opencode/basalt-tray.js"

test("同一会话按请求选模，手选始终优先，失败不改投，并同步推理档位与视频模态", async t => {
  const root = mkdtempSync(join(tmpdir(), "basalt-test-"))
  const previous = process.env.LOCALAPPDATA
  process.env.LOCALAPPDATA = root
  t.after(() => {
    if (previous === undefined) delete process.env.LOCALAPPDATA
    else process.env.LOCALAPPDATA = previous
    rmSync(root, { recursive: true, force: true })
  })
  const file = join(root, "BasaltTray", "models.json")
  const rows = [
    {
      id: "first",
      image: true,
      video: true,
      reasoning: ["xhigh", "high", "low", "none"],
      defaultEffort: "high",
      available: true,
      context: 1048576,
    },
    { id: "second", image: false, available: true, context: 8192 },
    { id: "third-thinker", image: true, video: false, reasoning: ["high", "low"], available: true, context: 131072 },
  ]
  mkdirSync(join(root, "BasaltTray"))
  writeFileSync(join(root, "BasaltTray", "language.txt"), "zh-CN")
  const publish = (selected, models = rows) =>
    writeFileSync(file, JSON.stringify({ version: 1, selected, models }))

  const provider = { package: "@opencode/ai/providers/openai-compatible", settings: { baseURL: "http://127.0.0.1:17891/v1" } }
  const models = new Map([["first", { limit: { output: 32000 } }]])
  const drafts = new Map()
  const editor = {
    provider: { get: k => k === "basalt" ? { provider, models } : undefined },
    update(k, id, cb) {
      assert.equal(k, "basalt")
      const d = { limit: {}, capabilities: {} }
      cb(d)
      drafts.set(id, d)
    },
  }
  let hook, transform, reloads = 0
  await plugin.setup({
    model: {
      transform(fn) { transform = fn; fn(editor) },
      reload() { reloads++ },
      list() { transform(editor) },
    },
    session: {
      hook(name, fn, scope) {
        assert.equal(name, "experimental.model.resolve")
        assert.equal(scope.providerID, "basalt")
        hook = fn
      },
    },
  })
  async function routeFull(kind = "primary", id = "tray-follow", providerID = "basalt", variant = undefined) {
    const e = { model: variant ? { providerID, id, variant } : { providerID, id }, kind }
    await hook(e)
    assert.equal(e.model.providerID, providerID)
    return e.model
  }
  async function route(kind = "primary", id = "tray-follow", providerID = "basalt") {
    return (await routeFull(kind, id, providerID)).id
  }

  await assert.rejects(route(), /记录/)
  publish("first")
  for (const kind of ["primary", "title", "compaction", "generate"]) assert.equal(await route(kind), "first")
  assert.equal(reloads, 1)
  assert.equal(drafts.get("tray-follow").limit.output, 32000)
  assert.deepEqual(drafts.get("tray-follow").capabilities.input, ["text", "image", "video"])
  assert.deepEqual(drafts.get("tray-follow").variants, [
    { id: "xhigh", settings: { reasoningEffort: "xhigh" } },
    { id: "high", settings: { reasoningEffort: "high" } },
    { id: "low", settings: { reasoningEffort: "low" } },
    { id: "none", settings: { reasoningEffort: "none" } },
  ])
  assert.equal(drafts.get("tray-follow").experimental?.defaultVariant, "high")

  // 支持推理档位变体无损透传，未知变体自动剥离防报错
  assert.deepEqual(await routeFull("primary", "tray-follow", "basalt", "xhigh"), {
    providerID: "basalt",
    id: "first",
    variant: "xhigh",
  })
  assert.deepEqual(await routeFull("primary", "tray-follow", "basalt", "unsupported-tier"), {
    providerID: "basalt",
    id: "first",
  })

  // 未显式配置 limit.output 的推理模型默认给 32768 上限
  assert.equal(drafts.get("third-thinker").limit.output, 32768)

  // 切换到旧格式（无 video / reasoning 字段）的非推理模型时向后兼容，且自动剥离旧会话携带的推理变体
  publish("second")
  assert.deepEqual(await routeFull("primary", "tray-follow", "basalt", "xhigh"), {
    providerID: "basalt",
    id: "second",
  })
  assert.equal(reloads, 2)
  assert.equal(drafts.get("tray-follow").limit.context, 8192)
  assert.equal(drafts.get("tray-follow").limit.output, 4096)
  assert.deepEqual(drafts.get("second").capabilities.input, ["text"])
  assert.equal(drafts.get("second").variants, undefined)

  assert.equal(await route("primary", "first"), "first")
  assert.equal(await route("primary", "fixed", "google"), "fixed")
  publish("missing")
  await assert.rejects(route(), /不可用/)
  publish("second", [{ ...rows[1], available: false }])
  await assert.rejects(route(), /不可用/)
  publish("first", [rows[0], rows[0]])
  await assert.rejects(route(), /记录/)
  publish("first", [{ ...rows[0], reasoning: ["bad/inject"] }])
  await assert.rejects(route(), /记录/)
  publish("first", [{ ...rows[0], defaultEffort: "not-in-list" }])
  await assert.rejects(route(), /记录/)
  publish("first")
  provider.settings.baseURL = "https://example.invalid"
  transform(editor)
  await assert.rejects(route(), /地址/)
  assert.equal(await route("primary", "fixed", "google"), "fixed")

  // 英文偏好与 paths.json 自定义端口联动：输出英文诊断报错并匹配自定义回环端口
  writeFileSync(join(root, "BasaltTray", "paths.json"), "// custom port & lang\n{\"port\":18090,\"language\":\"zh-CN\"}")
  writeFileSync(join(root, "BasaltTray", "language.txt"), "en-US")
  provider.settings.baseURL = "http://127.0.0.1:18090/v1"
  publish("first")
  transform(editor)
  assert.equal(await route(), "first")

  publish("missing")
  await assert.rejects(route(), /unavailable/i)
  writeFileSync(file, "{invalid")
  await assert.rejects(route(), /selection record/i)
})
