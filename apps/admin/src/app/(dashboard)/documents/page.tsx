import Link from 'next/link'
import { redirect } from 'next/navigation'
import { CDN_URL, getDocuments, getMe } from '@/services/lib/api'
import UploadForm from '@/components/features/documents/upload-form'
import DocumentRow from '@/components/features/documents/document-row'
import Card from '@/components/ui/card'
import ProgressBar from '@/components/ui/progress-bar'

export const metadata = { title: 'Tài liệu' }

const MB = 1024 ** 2
const PAGER = 'rounded-full border border-slate-300 bg-white px-4 py-2 text-sm font-semibold hover:bg-slate-100'

const TH = 'px-4 py-3 text-left text-xs font-semibold uppercase tracking-wide text-slate-500'

export default async function DocumentsPage({ searchParams }: {
  searchParams: Promise<{ before_created?: string; before_id?: string; seen?: string }>
}) {
  const me = await getMe()
  if (!me) redirect('/login')
  const { before_created, before_id, seen: seenRaw } = await searchParams
  const seen = Math.max(0, Number(seenRaw) || 0)
  const page = await getDocuments(
    before_created && before_id ? { created: before_created, id: before_id } : undefined,
  )
  const { items: docs, total } = page ?? { items: [], total: 0 }
  const last = docs[docs.length - 1]
  const hasMore = seen + docs.length < total

  return (
    <div className="space-y-8">
      <div className="grid gap-6 md:grid-cols-2">
        <Card className="space-y-3 p-6">
          <h2 className="text-sm font-semibold text-slate-500">Dung lượng</h2>
          <p className="text-2xl font-bold">
            {(me.used_bytes / MB).toFixed(1)} MB <span className="text-base font-medium text-slate-500">/ {(me.quota_bytes / MB).toFixed(0)} MB</span>
          </p>
          <ProgressBar value={me.used_bytes} max={me.quota_bytes} />
        </Card>
        <Card className="p-6">
          <h2 className="mb-3 text-sm font-semibold text-slate-500">Tải tài liệu lên</h2>
          <UploadForm />
        </Card>
      </div>

      <section>
        <h1 className="mb-4 text-2xl font-bold">Tài liệu</h1>
        {!page ? (
          <Card className="p-10 text-center text-red-600">Không tải được danh sách tài liệu. Hãy thử lại sau.</Card>
        ) : docs.length === 0 ? (
          <Card className="p-10 text-center text-slate-500">Chưa có tài liệu nào. Hãy tải tài liệu đầu tiên lên.</Card>
        ) : (
          <Card className="overflow-x-auto">
            <table className="w-full text-sm">
              <thead className="border-b border-slate-200 bg-slate-50">
                <tr>
                  {['Tên', 'Loại', 'Dung lượng', 'Ngày tải', ''].map(h => (
                    <th key={h} className={TH}>{h}</th>
                  ))}
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100">
                {docs.map(doc => (
                  <DocumentRow key={doc.id} doc={doc} cdn={CDN_URL} />
                ))}
              </tbody>
            </table>
          </Card>
        )}
      </section>

      <nav className="flex items-center justify-between gap-4" aria-label="Phân trang">
        <span className="text-sm text-slate-500">
          {docs.length ? `${seen + 1}-${seen + docs.length}` : 0} / {total}
        </span>
        <div className="flex gap-3">
          {before_created && <Link href="/documents" className={PAGER}>Về đầu</Link>}
          {hasMore && last && (
            <Link
              className={PAGER}
              href={`/documents?${new URLSearchParams({
                before_created: last.created_at,
                before_id: last.id,
                seen: String(seen + docs.length),
              })}`}
            >
              Trang sau
            </Link>
          )}
        </div>
      </nav>
    </div>
  )
}
