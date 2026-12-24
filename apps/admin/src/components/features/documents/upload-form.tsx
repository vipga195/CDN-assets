'use client'

import { useActionState, useState } from 'react'
import { upload } from './actions'
import Button from '@/components/ui/button'
import Alert from '@/components/ui/alert'

const MAX_DOCUMENT_BYTES = 20 * 1024 * 1024 // keep in sync with ImgOptions.MaxDocumentBytes in the API

export default function UploadForm() {
  const [error, action, pending] = useActionState(upload, null)
  const [tooLarge, setTooLarge] = useState(false)

  return (
    <form action={action} className="space-y-3">
      <input
        type="file"
        name="file"
        accept=".pdf,.doc,.docx,.xls,.xlsx,.ppt,.pptx"
        required
        onChange={(e) => setTooLarge((e.target.files?.[0]?.size ?? 0) > MAX_DOCUMENT_BYTES)}
        className="block w-full text-sm text-slate-600 file:mr-4 file:rounded-full file:border-0 file:bg-slate-100 file:px-4 file:py-2 file:font-semibold file:text-slate-700 hover:file:bg-slate-200"
      />
      <p className="text-xs text-slate-500">PDF, Word, Excel hoặc PowerPoint, tối đa 20MB. File Office được chuyển sang PDF để xem trước, có thể mất tới 1 phút.</p>
      {tooLarge && <Alert>Tài liệu tối đa 20MB</Alert>}
      {error && <Alert>{error}</Alert>}
      <Button disabled={pending || tooLarge}>{pending ? 'Đang tải và chuyển đổi...' : 'Tải lên'}</Button>
    </form>
  )
}
