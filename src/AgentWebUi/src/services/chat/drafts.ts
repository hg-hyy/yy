import { create } from 'zustand'
import type { TranslationMessage } from '../../i18n/index.js'
import { createId } from '../../utils/id.js'
import {
  cancelUpload,
  isImage,
  resolveMimeType,
  uploadAttachment,
  useUploads,
  validateFiles,
  type UploadTask,
} from '../attachments.js'
import type { FileAttachment } from './types.js'

export type DraftAttachment = {
  /** 本地标识，也是 IndexedDB 原件与上传任务的 key */
  id: string
  file: File
  isImage: boolean
  previewUrl: string | null
  /**
   * 纯文本附件的内联正文（2026-11-29，P2-33）。
   * <p>没配 DeepSeek Key、只配了本地 Agent 宿主时，附件走不了 Files API（宿主也不收二进制），
   * 于是把文本读出来直接拼进提问——附件不再是"必须先有云端 Key"才能用的功能。</p>
   */
  inlineText?: string
}

type Draft = { text: string; attachments: DraftAttachment[] }

export const EMPTY_DRAFT: Draft = { text: '', attachments: [] }

/** 草稿只保存在本次页面的内存中，独立于会话详情缓存；null 是新对话的草稿。 */
export const useDrafts = create<{ drafts: Map<string | null, Draft> }>(() => ({
  drafts: new Map(),
}))

export const getDraft = (sessionId: string | null): Draft =>
  useDrafts.getState().drafts.get(sessionId) ?? EMPTY_DRAFT

const updateDraft = (sessionId: string | null, update: (draft: Draft) => Draft) =>
  useDrafts.setState((state) => {
    const draft = update(state.drafts.get(sessionId) ?? EMPTY_DRAFT)
    const drafts = new Map(state.drafts)
    if (draft.text || draft.attachments.length > 0) {
      drafts.set(sessionId, draft)
    } else {
      drafts.delete(sessionId)
    }
    return { drafts }
  })

export const setDraftText = (sessionId: string | null, text: string) =>
  updateDraft(sessionId, (draft) => ({ ...draft, text }))

/** 可以内联进提问的文本类文件（按扩展名，保守列举；其余格式无 Key 时明确拒绝）。 */
const INLINE_TEXT_EXT =
  /\.(txt|text|md|markdown|csv|tsv|json|jsonl|log|xml|ya?ml|ini|cfg|conf|sql|cs|ts|tsx|js|jsx|py|java|go|rs|sh|ps1|bat|html?|css|srt)$/i

/** 内联正文上限：超长文件截断（附件进上下文就是烧 token，别把整个日志塞进去）。 */
const INLINE_TEXT_LIMIT = 20000

/**
 * 无 DeepSeek Key 时的附件通路（2026-11-29，P2-33）。
 * <p>读文本 → 记进草稿 → 任务标 done（serverId 为空串，不发任何网络请求）。
 * 发送时 <see cref="prepareDraftMessage"/> 把它拼进提问；不进入 `files`，因此不触发上传。</p>
 */
const inlineAttachment = (sessionId: string | null, attachment: DraftAttachment) => {
  useUploads.setState((state) => ({ tasks: { ...state.tasks, [attachment.id]: { status: 'uploading' } } }))

  void attachment.file
    .text()
    .then((raw) => {
      const text = raw.length > INLINE_TEXT_LIMIT ? `${raw.slice(0, INLINE_TEXT_LIMIT)}\n…（已截断）` : raw
      updateDraft(sessionId, (draft) => ({
        ...draft,
        attachments: draft.attachments.map((item) =>
          item.id === attachment.id ? { ...item, inlineText: text } : item
        ),
      }))
      useUploads.setState((state) => ({
        tasks: { ...state.tasks, [attachment.id]: { status: 'done', serverId: '' } },
      }))
    })
    .catch(() => {
      useUploads.setState((state) => ({
        tasks: {
          ...state.tasks,
          [attachment.id]: { status: 'error', error: { key: 'uploadFileStatusFailed' }, retryable: true },
        },
      }))
    })
}

const upload = (attachment: DraftAttachment, apiKey: string) => {
  // 上传任务负责记录错误，输入框的附件卡片展示失败及重试入口。
  void uploadAttachment(
    apiKey,
    attachment.id,
    attachment.file,
    attachment.file.name,
    attachment.isImage
  ).catch(() => {})
}

/** 整批校验通过后才创建预览和开始上传。 */
export const addDraftFiles = (
  sessionId: string | null,
  files: File[],
  apiKey: string
): TranslationMessage | null => {
  if (files.length === 0) {
    return null
  }
  const error = validateFiles(files, getDraft(sessionId).attachments.length)
  if (error) {
    return error
  }
  // ★ 2026-11-29(P2-33)：没有 DeepSeek Key ⇒ 走内联，只收文本类文件。
  //   旧实现一律调用 Files API：没 Key 时上传必然失败，附件卡永远"上传中/失败"，
  //   而本地 Agent 宿主根本不需要这份云端文件。
  const inlineMode = !apiKey
  if (inlineMode && files.some((file) => !INLINE_TEXT_EXT.test(file.name))) {
    return { key: 'uploadNeedsKeyTextOnly' }
  }

  const added = files.map((file): DraftAttachment => {
    const image = isImage(resolveMimeType(file))
    return {
      id: createId(),
      file,
      isImage: image,
      previewUrl: image ? URL.createObjectURL(file) : null,
    }
  })
  updateDraft(sessionId, (draft) => ({ ...draft, attachments: [...draft.attachments, ...added] }))

  if (inlineMode) added.forEach((attachment) => inlineAttachment(sessionId, attachment))
  else added.forEach((attachment) => upload(attachment, apiKey))
  return null
}

export const retryDraftAttachment = (
  sessionId: string | null,
  attachmentId: string,
  apiKey: string
) => {
  const attachment = getDraft(sessionId).attachments.find((item) => item.id === attachmentId)
  if (!attachment) return

  // 内联附件重试 = 重新读一次文本（没有网络请求可重试）
  if (!apiKey) {
    inlineAttachment(sessionId, { ...attachment, inlineText: undefined })
    return
  }
  upload(attachment, apiKey)
}

/** 发送按钮和实际提交共用规则：有内容，且全部附件已上传成功。 */
export const prepareDraftMessage = (draft: Draft, tasks: Record<string, UploadTask>) => {
  const inlineParts: string[] = []
  const files: (FileAttachment & { serverId: string; blob: Blob })[] = []

  for (const attachment of draft.attachments) {
    const task = tasks[attachment.id]

    // 内联附件：正文直接进提问，不占 files（因而不触发任何上传）
    if (attachment.inlineText !== undefined || (task?.status === 'done' && !task.serverId)) {
      if (attachment.inlineText === undefined) return null   // 还在读文本
      inlineParts.push(`【附件：${attachment.file.name}】\n${attachment.inlineText}`)
      continue
    }

    if (task?.status !== 'done' || !task.serverId) {
      return null
    }
    files.push({
      id: attachment.id,
      serverId: task.serverId,
      name: attachment.file.name,
      size: attachment.file.size,
      isImage: attachment.isImage,
      mimeType: resolveMimeType(attachment.file),
      blob: attachment.file,
    })
  }

  const text = [draft.text.trim(), ...inlineParts].filter((part) => part.length > 0).join('\n\n')
  // ★ 纯图片发送（正文为空、只有 files）必须仍然允许：旧行为不能因为加了内联文本而退化
  if (!text && files.length === 0) {
    return null
  }
  return { text, files }
}

const releaseAttachment = (attachment: DraftAttachment, cancel: boolean) => {
  if (cancel) {
    cancelUpload(attachment.id)
  }
  if (attachment.previewUrl) {
    URL.revokeObjectURL(attachment.previewUrl)
  }
}

export const removeDraftAttachment = (sessionId: string | null, attachmentId: string) => {
  const attachment = getDraft(sessionId).attachments.find((item) => item.id === attachmentId)
  if (!attachment) {
    return
  }
  releaseAttachment(attachment, true)
  updateDraft(sessionId, (draft) => ({
    ...draft,
    attachments: draft.attachments.filter((item) => item.id !== attachmentId),
  }))
}

/** 发送成功后原件与 serverId 已交给会话，释放预览但保留上传完成态。 */
export const clearSentDraft = (sessionId: string | null) => {
  getDraft(sessionId).attachments.forEach((attachment) => releaseAttachment(attachment, false))
  updateDraft(sessionId, () => EMPTY_DRAFT)
}

/** 删除会话或替换历史成功后，释放尚未发送的草稿及上传任务。 */
export const clearDraft = (sessionId: string | null) => {
  getDraft(sessionId).attachments.forEach((attachment) => releaseAttachment(attachment, true))
  updateDraft(sessionId, () => EMPTY_DRAFT)
}

export const clearAllDrafts = () => {
  for (const draft of useDrafts.getState().drafts.values()) {
    draft.attachments.forEach((attachment) => releaseAttachment(attachment, true))
  }
  useDrafts.setState({ drafts: new Map() })
}
