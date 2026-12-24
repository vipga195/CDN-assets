-- 005: Documents (pdf, doc, docx, xls, xlsx, ppt, pptx), kept separate from images and videos.
-- Back up the DB before running: psql -v ON_ERROR_STOP=1 -f 005_documents.sql
BEGIN;

CREATE TABLE documents (
  id UUID PRIMARY KEY,
  user_id BIGINT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
  project_id BIGINT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
  filename TEXT NOT NULL,
  ext TEXT NOT NULL CHECK (ext IN ('pdf','doc','docx','xls','xlsx','ppt','pptx')),
  size_bytes BIGINT NOT NULL CHECK (size_bytes > 0),
  -- Size of the stored preview PDF. 0 = the original is a PDF and is its own preview; NULL = no preview.
  preview_bytes BIGINT CHECK (preview_bytes >= 0),
  created_at TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX documents_project_created_idx ON documents(project_id, created_at DESC);
CREATE INDEX documents_user_created_idx ON documents(user_id, created_at DESC, id DESC);

COMMIT;
-- Rollback: DROP TABLE documents;
