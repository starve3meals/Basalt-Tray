import { readFileSync } from "node:fs"
import { join } from "node:path"

const provider = "basalt"
const follow = "tray-follow"
const effortPattern = /^[A-Za-z0-9_-]{1,32}$/

function validEfforts(list) {
  if (list === undefined) return []
  if (!Array.isArray(list) || list.length > 16) return null
  const seen = new Set()
  for (const item of list) {
    if (typeof item !== "string" || !effortPattern.test(item) || seen.has(item))
      return null
    seen.add(item)
  }
  return list
}

function parseLangTag(raw) {
  if (typeof raw !== "string") return null
  const lower = raw.trim().toLowerCase().replace(/_/g, "-")
  if (!lower || lower.length > 32) return null
  if (lower === "zh" || lower === "cn" || lower === "chinese" || lower.startsWith("zh-")) return "zh"
  if (lower === "en" || lower === "english" || lower.startsWith("en-")) return "en"
  return null
}

function stripLineComments(text) {
  let out = ""
  let quoted = false
  for (let i = 0; i < text.length; i++) {
    const c = text[i]
    if (quoted) {
      out += c
      if (c === "\\" && i + 1 < text.length) { out += text[++i]; continue }
      if (c === "\"") quoted = false
      continue
    }
    if (c === "\"") { quoted = true; out += c; continue }
    if (c === "/" && text[i + 1] === "/") {
      while (i < text.length && text[i] !== "\n" && text[i] !== "\r") i++
      if (i < text.length) out += text[i]
      continue
    }
    out += c
  }
  return out
}

function resolveSettings() {
  let port = 17891
  let lang = null
  const envPort = Number.parseInt(String(process.env.BASALT_PORT ?? "").trim(), 10)
  if (Number.isInteger(envPort) && envPort > 0 && envPort <= 65535) port = envPort
  const home = process.env.LOCALAPPDATA ? join(process.env.LOCALAPPDATA, "BasaltTray") : ""
  if (home) {
    try {
      const cfgRaw = readFileSync(join(home, "paths.json"), "utf8").replace(/^\uFEFF/, "")
      const cfg = JSON.parse(stripLineComments(cfgRaw))
      if (Number.isInteger(cfg?.port) && cfg.port > 0 && cfg.port <= 65535) port = cfg.port
      lang = parseLangTag(cfg?.language)
    } catch {}
    try {
      const savedLang = parseLangTag(readFileSync(join(home, "language.txt"), "utf8").replace(/^\uFEFF/, ""))
      if (savedLang) lang = savedLang
    } catch {}
  }
  if (!lang) lang = parseLangTag(process.env.BASALT_LANG)
  if (!lang) {
    let sys = ""
    try { sys = Intl.DateTimeFormat().resolvedOptions().locale || "" } catch {}
    lang = /^zh/i.test(sys) ? "zh" : "en"
  }
  return { endpoint: `http://127.0.0.1:${port}/v1`, isEn: lang === "en" }
}

function t(isEn, zh, en) {
  return isEn ? en : zh
}

// 仅接受托盘写入的模型元数据。文件不能改变提供商、请求地址或插件路径。
function selection(isEn = false) {
  const file = join(process.env.LOCALAPPDATA, "BasaltTray", "models.json")
  const data = JSON.parse(readFileSync(file, "utf8").replace(/^\uFEFF/, ""))
  if (data.version !== 1 || !Array.isArray(data.models) || typeof data.selected !== "string")
    throw new Error(t(isEn, "Basalt 托盘选模记录无效", "Invalid Basalt Tray model selection record"))
  const names = new Set()
  for (const m of data.models) {
    const efforts = validEfforts(m?.reasoning)
    const defEffort = m?.defaultEffort ?? null
    if (!m || typeof m.id !== "string" || !m.id || m.id.length > 512 || m.id.trim() !== m.id ||
        /[\x00-\x1f\x7f]/.test(m.id) || names.has(m.id) || m.id === follow ||
        !Number.isSafeInteger(m.context) || m.context < 0 ||
        typeof m.image !== "boolean" ||
        (m.video !== undefined && typeof m.video !== "boolean") ||
        efforts === null ||
        (defEffort !== null && (typeof defEffort !== "string" || !effortPattern.test(defEffort) ||
          (efforts.length > 0 && !efforts.includes(defEffort)))) ||
        typeof m.available !== "boolean")
      throw new Error(t(isEn, "Basalt 模型列表无效", "Invalid Basalt model catalog"))
    names.add(m.id)
  }
  return data
}

function configuredVariantIds(configured) {
  if (Array.isArray(configured?.variants) && configured.variants.length > 0)
    return configured.variants.map(v => v?.id).filter(id => typeof id === "string" && id.length > 0)
  if (configured?.variants && typeof configured.variants === "object" && !Array.isArray(configured.variants))
    return Object.keys(configured.variants).filter(k => configured.variants[k]?.disabled !== true)
  return []
}

function applyLimits(draft, item, configured) {
  const modalities = ["text"]
  if (item.image) modalities.push("image")
  if (item.video) modalities.push("video")
  draft.capabilities.input = modalities
  draft.limit.context = item.context
  const efforts = Array.isArray(item.reasoning) ? item.reasoning : []
  const fallbackOutput = efforts.length > 0 ? 32768 : 8192
  const budget = configured?.limit?.output || fallbackOutput
  draft.limit.output = Math.min(budget, Math.floor(item.context / 2))
  const explicitVariants = configuredVariantIds(configured)
  if (efforts.length > 0 && explicitVariants.length === 0) {
    draft.variants = efforts.map(id => ({ id, settings: { reasoningEffort: id } }))
    const defEffort = item.defaultEffort || (efforts.includes("high") ? "high" : efforts[0])
    if (defEffort && !configured?.experimental?.defaultVariant)
      draft.experimental = { ...draft.experimental, defaultVariant: defEffort }
    return new Set(efforts)
  }
  return new Set(explicitVariants)
}

/**
 * 只有用户选择跟随入口时才为当前请求解析具体模型。
 * 明确点名的本地模型、其他提供商和已有会话的选择均保持原样。
 */
export default {
  id: "basalt.tray",
  async setup(ctx) {
    let registry
    let variantMap = new Map()
    await ctx.model.transform(editor => {
      registry = undefined
      variantMap = new Map()
      const { endpoint, isEn } = resolveSettings()
      const source = editor.provider.get(provider)
      if (source?.provider?.settings?.baseURL !== endpoint ||
          source.provider.package !== "@opencode/ai/providers/openai-compatible") return
      let data
      try { data = selection(isEn) }
      catch { return } // 首次登录时托盘可能尚未启动，仍允许使用其他提供商。
      for (const item of data.models) {
        if (!item.available || item.context < 2) continue
        const configured = source.models.get(item.id)
        editor.update(provider, item.id, draft => {
          if (!configured) draft.name = item.id
          variantMap.set(item.id, applyLimits(draft, item, configured))
        })
        if (item.id === data.selected)
          editor.update(provider, follow, draft => applyLimits(draft, item, configured))
      }
      registry = JSON.stringify(data)
    })

    await ctx.session.hook("experimental.model.resolve", async event => {
      if (event.model.providerID !== provider || event.model.id !== follow) return
      const { isEn } = resolveSettings()
      let data
      try { data = selection(isEn) }
      catch {
        throw new Error(t(isEn,
          "没有有效的 Basalt 托盘选模记录，请先打开托盘核对服务",
          "No valid Basalt Tray model selection record found; open Basalt Tray to check the service"))
      }
      const chosen = data.models.find(m => m.id === data.selected)
      if (!chosen?.available || chosen.context < 2)
        throw new Error(t(isEn,
          "首选模型不可用或上下文未知，请在 Basalt 托盘重新选择",
          "Preferred model is unavailable or has unknown context length; reselect in Basalt Tray"))
      const expected = JSON.stringify(data)
      if (registry !== expected) {
        await ctx.model.reload()
        await ctx.model.list()
      }
      if (registry !== expected)
        throw new Error(t(isEn,
          "Basalt 模型列表或本地地址已变化，请核对后重试",
          "Basalt model catalog or local endpoint changed; verify config and retry"))
      const requestedVariant = typeof event.model.variant === "string" && event.model.variant
        ? event.model.variant : undefined
      const allowedVariants = variantMap.get(chosen.id)
      const keepVariant = requestedVariant && allowedVariants?.has(requestedVariant)
      event.model = keepVariant
        ? { providerID: provider, id: chosen.id, variant: requestedVariant }
        : { providerID: provider, id: chosen.id }
    }, { providerID: provider })
  },
}
