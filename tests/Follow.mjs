import assert from "node:assert/strict"
import { mkdtempSync, mkdirSync, writeFileSync, rmSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { test } from "node:test"
import plugin from "../opencode/basalt-tray.js"

test("同一会话按请求选模，手选始终优先，失败不改投", async t => {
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
    { id: "first", image: true, available: true, context: 1048576 },
    { id: "second", image: false, available: true, context: 8192 },
  ]
  mkdirSync(join(root, "BasaltTray"))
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
  async function route(kind = "primary", id = "tray-follow", providerID = "basalt") {
    const e = { model: { providerID, id }, kind }
    await hook(e)
    assert.equal(e.model.providerID, providerID)
    return e.model.id
  }
  await assert.rejects(route(), /记录/)
  publish("first")
  for (const kind of ["primary", "title", "compaction", "generate"]) assert.equal(await route(kind), "first")
  assert.equal(reloads, 1)
  assert.equal(drafts.get("tray-follow").limit.output, 32000)
  assert.deepEqual(drafts.get("tray-follow").capabilities.input, ["text", "image"])
  publish("second")
  assert.equal(await route(), "second")
  assert.equal(reloads, 2)
  assert.equal(drafts.get("tray-follow").limit.context, 8192)
  assert.equal(drafts.get("tray-follow").limit.output, 4096)
  assert.deepEqual(drafts.get("second").capabilities.input, ["text"])
  assert.equal(await route("primary", "first"), "first")
  assert.equal(await route("primary", "fixed", "google"), "fixed")
  publish("missing")
  await assert.rejects(route(), /不可用/)
  publish("second", [{ ...rows[1], available: false }])
  await assert.rejects(route(), /不可用/)
  publish("first", [rows[0], rows[0]])
  await assert.rejects(route(), /记录/)
  publish("first")
  provider.settings.baseURL = "https://example.invalid"
  transform(editor)
  await assert.rejects(route(), /地址/)
  assert.equal(await route("primary", "fixed", "google"), "fixed")
})
