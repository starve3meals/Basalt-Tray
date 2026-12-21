import { readFileSync } from "node:fs"
import { join } from "node:path"

const provider = "basalt"
const follow = "tray-follow"
const endpoint = "http://127.0.0.1:17891/v1"

// 仅接受托盘写入的模型元数据。文件不能改变提供商、请求地址或插件路径。
function selection() {
  const file = join(process.env.LOCALAPPDATA, "BasaltTray", "models.json")
  const data = JSON.parse(readFileSync(file, "utf8").replace(/^\uFEFF/, ""))
  if (data.version !== 1 || !Array.isArray(data.models) || typeof data.selected !== "string")
    throw new Error("Basalt 托盘选模记录无效")
  const names = new Set()
  for (const m of data.models) {
    if (!m || typeof m.id !== "string" || !m.id || m.id.length > 512 || m.id.trim() !== m.id ||
        /[\x00-\x1f\x7f]/.test(m.id) || names.has(m.id) || m.id === follow ||
        !Number.isSafeInteger(m.context) || m.context < 0 ||
        typeof m.image !== "boolean" || typeof m.available !== "boolean")
      throw new Error("Basalt 模型列表无效")
    names.add(m.id)
  }
  return data
}

function applyLimits(draft, item, configured) {
  draft.capabilities.input = item.image ? ["text", "image"] : ["text"]
  draft.limit.context = item.context
  const budget = configured?.limit?.output || 8192
  draft.limit.output = Math.min(budget, Math.floor(item.context / 2))
}

/**
 * 只有用户选择跟随入口时才为当前请求解析具体模型。
 * 明确点名的本地模型、其他提供商和已有会话的选择均保持原样。
 */
export default {
  id: "basalt.tray",
  async setup(ctx) {
    let registry
    await ctx.model.transform(editor => {
      registry = undefined
      const source = editor.provider.get(provider)
      if (source?.provider?.settings?.baseURL !== endpoint ||
          source.provider.package !== "@opencode/ai/providers/openai-compatible") return
      let data
      try { data = selection() }
      catch { return } // 首次登录时托盘可能尚未启动，仍允许使用其他提供商。
      for (const item of data.models) {
        if (!item.available || item.context < 2) continue
        const configured = source.models.get(item.id)
        editor.update(provider, item.id, draft => {
          if (!configured) draft.name = item.id
          applyLimits(draft, item, configured)
        })
        if (item.id === data.selected)
          editor.update(provider, follow, draft => applyLimits(draft, item, configured))
      }
      registry = JSON.stringify(data)
    })

    await ctx.session.hook("experimental.model.resolve", async event => {
      if (event.model.providerID !== provider || event.model.id !== follow) return
      let data
      try { data = selection() }
      catch { throw new Error("没有有效的 Basalt 托盘选模记录，请先打开托盘核对服务") }
      const chosen = data.models.find(m => m.id === data.selected)
      if (!chosen?.available || chosen.context < 2)
        throw new Error("首选模型不可用或上下文未知，请在 Basalt 托盘重新选择")
      const expected = JSON.stringify(data)
      if (registry !== expected) {
        await ctx.model.reload()
        await ctx.model.list()
      }
      if (registry !== expected)
        throw new Error("Basalt 模型列表或本地地址已变化，请核对后重试")
      event.model = { providerID: provider, id: chosen.id }
    }, { providerID: provider })
  },
}
