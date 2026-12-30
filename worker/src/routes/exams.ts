/**
 * 考试：一场考试 + 全部成绩，整批一个事务。
 * 单开一个端点而不是走 /:entity，理由是它是成批的事实数据：
 * 1 条 exam + 48 条 score 用通用端点就是 49 次往返，跨境每次 100–300ms，
 * 导一次成绩要等十五秒。整批一次往返，失败整场回滚 —— 成绩导入要的就是这个原子性。
 */
import type { Env } from '../types';
import { requireAuth } from '../auth';
import {
  HttpError,
  bit,
  changeStmt,
  chunk,
  intOrNull,
  json,
  now,
  optionalString,
  readJson,
  requireString,
} from '../util';

interface ExamDto {
  id?: string;
  periodId?: string;
  name?: string;
  fullScore?: number;
  examDate?: string | null;
  importedAt?: number;
  sourceFile?: string | null;
}

interface ScoreDto {
  studentId?: string;
  score?: number | null;
  absent?: boolean;
}

export async function upsertExam(env: Env, request: Request): Promise<Response> {
  const claims = await requireAuth(env, request);
  const body = await readJson<{ action?: string; exam?: ExamDto; id?: string; scores?: ScoreDto[] }>(request);
  const action = body.action ?? 'upsert';

  if (action === 'delete') {
    const id = requireString(body.exam?.id ?? body.id, 'id', 40);
    const at = now();
    await env.DB.batch([
      env.DB.prepare('UPDATE exams SET deleted_at = ? WHERE id = ? AND class_id = ?').bind(at, id, claims.cid),
      env.DB.prepare('DELETE FROM exam_scores WHERE exam_id = ? AND class_id = ?').bind(id, claims.cid),
      changeStmt(env.DB, claims.cid, 'exams', id, 'delete', at),
    ]);
    return json({ ok: true, id, action });
  }

  const exam = body.exam;
  if (!exam) throw new HttpError(422, 'no_payload', '请求体里找不到 exam 对象');
  const id = requireString(exam.id, 'id', 40);
  const periodId = requireString(exam.periodId, 'periodId', 40);
  const at = now();
  const fullScore = typeof exam.fullScore === 'number' && exam.fullScore > 0 ? exam.fullScore : 750;
  const scores = body.scores;

  // 先查考试 id 本身：已被别班占用或已被删除的，回 409（客户端对 exam 类型的非 unknown_* 4xx 一律 Drop 出队，
  // 不会触发改号，也不会无限重试）。409 exam_deleted 也拦住旧设备 outbox 里迟到的 upsert 复活已删考试。
  const existingExam = await env.DB.prepare('SELECT class_id, deleted_at FROM exams WHERE id = ?')
    .bind(id)
    .first<{ class_id: string; deleted_at: number | null }>();

  if (existingExam && existingExam.class_id !== claims.cid) {
    throw new HttpError(409, 'exam_foreign', '这场考试的编号在云端属于另一个班级，本次修改未上传');
  }
  if (existingExam && existingExam.deleted_at !== null && existingExam.deleted_at !== undefined) {
    throw new HttpError(409, 'exam_deleted', '这场考试已被删除，本机待推送的旧修改已撤回');
  }

  // 外键归属校验放在 batch 之前：本班周期还没上云（或别班周期）回 422 unknown_period 让客户端安全重试；
  // 缺学生回 422 unknown_student，绝不把 500 外键错误或别班脏数据写进库。
  await requireExamRefs(env, claims.cid, periodId, scores);

  const stmts: D1PreparedStatement[] = [
    env.DB.prepare(
      `INSERT INTO exams (id, class_id, period_id, name, full_score, exam_date, imported_at, source_file, deleted_at)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, NULL)
       ON CONFLICT(id) DO UPDATE SET
         period_id = excluded.period_id,
         name = excluded.name, full_score = excluded.full_score, exam_date = excluded.exam_date,
         imported_at = excluded.imported_at, source_file = excluded.source_file, deleted_at = NULL
       WHERE exams.class_id = excluded.class_id`,
    ).bind(
      id,
      claims.cid,
      periodId,
      requireString(exam.name, 'name', 60),
      fullScore,
      optionalString(exam.examDate, 20),
      intOrNull(exam.importedAt) ?? at,
      optionalString(exam.sourceFile, 260),
    ),
    changeStmt(env.DB, claims.cid, 'exams', id, 'upsert', at),
  ];

  if (Array.isArray(scores)) {
    // 重导减人时，被去掉的学生也要写 changelog（'delete'）：sync.ts 按 row_id 查不到行就会放进 deleted.exam_scores，
    // 否则其他设备根本不知道这些分数被撤掉，会一直留着幽灵成绩。
    const oldRows = await env.DB.prepare('SELECT student_id FROM exam_scores WHERE exam_id = ? AND class_id = ?')
      .bind(id, claims.cid)
      .all<{ student_id: string }>();
    const newStudentIds = new Set(scores.map((s) => s.studentId).filter((v): v is string => typeof v === 'string'));
    const removedStudentIds = (oldRows.results ?? [])
      .map((r) => r.student_id)
      .filter((sid) => !newStudentIds.has(sid));

    // 重导同一场是修数据：先清空再写，避免上一版多出来的行残留
    stmts.push(env.DB.prepare('DELETE FROM exam_scores WHERE exam_id = ? AND class_id = ?').bind(id, claims.cid));
    for (const s of scores) {
      const studentId = requireString(s.studentId, 'studentId', 40);
      const absent = !!s.absent;
      const score = typeof s.score === 'number' && Number.isFinite(s.score) ? s.score : null;
      if (!absent && score === null) throw new HttpError(422, 'score_required', `${studentId} 非缺考但没有分数`);
      stmts.push(
        env.DB.prepare('INSERT INTO exam_scores (exam_id, student_id, class_id, score, absent) VALUES (?, ?, ?, ?, ?)')
          .bind(id, studentId, claims.cid, absent ? null : score, bit(absent)),
      );
      stmts.push(changeStmt(env.DB, claims.cid, 'exam_scores', `${id}:${studentId}`, 'upsert', at));
    }
    for (const sid of removedStudentIds) {
      stmts.push(changeStmt(env.DB, claims.cid, 'exam_scores', `${id}:${sid}`, 'delete', at));
    }
  }

  await env.DB.batch(stmts);
  return json({ ok: true, examId: id, scores: Array.isArray(scores) ? scores.length : null });
}

/** /exams 专属的本班引用校验：period_id 必须属于本班，scores 里的学生也必须属于本班（分批防 D1 参数上限）。 */
async function requireExamRefs(
  env: Env,
  classId: string,
  periodId: string,
  scores: ScoreDto[] | undefined,
): Promise<void> {
  const p = await env.DB.prepare('SELECT id FROM periods WHERE class_id = ? AND id = ?')
    .bind(classId, periodId)
    .first<{ id: string }>();
  if (!p) {
    throw new HttpError(422, 'unknown_period', '云端还没有这个周期或周期不属于本班，等周期同步上去后这场考试会重试');
  }

  if (!Array.isArray(scores) || scores.length === 0) return;
  const sids = [...new Set(scores.map((s) => requireString(s.studentId, 'studentId', 40)))];
  const found = new Set<string>();
  for (const part of chunk(sids, 80)) {
    const ph = part.map(() => '?').join(',');
    const rows = await env.DB.prepare(`SELECT id FROM students WHERE class_id = ? AND id IN (${ph})`)
      .bind(classId, ...part)
      .all<{ id: string }>();
    for (const r of rows.results ?? []) found.add(r.id);
  }
  const missing = sids.filter((sid) => !found.has(sid));
  if (missing.length > 0) {
    throw new HttpError(422, 'unknown_student', `云端还没有这些学生（共 ${missing.length} 人）或学生不属于本班，等名单同步后会自动重试`);
  }
}
