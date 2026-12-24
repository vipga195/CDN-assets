'use client'

import { useState, useTransition } from 'react'
import { remove } from './actions'
import type { Doc } from '@/services/lib/api'
import Button from '@/components/ui/button'

const linkClass = 'inline-flex items-center justify-center rounded-full border border-slate-300 bg-white px-3 py-1.5 text-sm font-semibold text-slate-700 transition-colors hover:bg-slate-100'

export default function DocumentRow({ doc, cdn }: { doc: Doc; cdn: string }) {
  const [error, setError] = useState<string | null>(null)
  const [copied, setCopied] = useState(false)
  const [pending, start] = useTransition()

  const copyLink = async () => {
    const link = doc.has_preview ? `${cdn}/d/${doc.id}` : `${cdn}/d/${doc.id}/download`
    await navigator.clipboard.writeText(link)
    setCopied(true)
    setTimeout(() => setCopied(false), 1500)
  }

  const onRemove = () => {
    if (!confirm(`Xoá tài liệu "${doc.filename}"?`)) return
    start(async () => setError(await remove(doc.id)))
  }

  return (
    <tr>
      <td className="px-4 py-3">
        <span className="block max-w-xs truncate font-medium" title={doc.filename}>{doc.filename}</span>
      </td>
      <td className="px-4 py-3 text-slate-600">{doc.ext.toUpperCase()}</td>
      <td className="px-4 py-3 text-slate-600">{Math.round(doc.size_bytes / 1024)} KB</td>
      <td className="px-4 py-3 text-slate-600">{new Date(doc.created_at).toLocaleDateString('vi-VN', { timeZone: 'Asia/Ho_Chi_Minh' })}</td>
      <td className="px-4 py-3">
        {error && <p role="alert" className="mb-1 text-right text-xs text-red-600">{error}</p>}
        <div className="flex justify-end gap-2">
          {doc.has_preview ? (
            <a href={`${cdn}/d/${doc.id}`} target="_blank" rel="noopener noreferrer" className={linkClass}>Xem</a>
          ) : (
            <span className="text-xs text-slate-500">Không có bản xem trước</span>
          )}
          <Button type="button" variant="secondary" size="sm" onClick={copyLink}>{copied ? 'Đã copy' : 'Copy link'}</Button>
          <a href={`${cdn}/d/${doc.id}/download`} className={linkClass}>Tải bản gốc</a>
          <Button size="sm" variant="danger" disabled={pending} onClick={onRemove}>Xoá</Button>
        </div>
      </td>
    </tr>
  )
}
