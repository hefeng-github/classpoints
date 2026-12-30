/**
 * 考试同步一致性与周期结转原子性专项回归（T1–T8）。
 *
 * 运行前置：本地 `wrangler dev --port <port> --local --persist-to <dir>`（全新或残留库均可，
 * 本文件自己建独立班级、周期、学生与考试，不依赖其他测试残留，也不碰正式班）。
 * 环境变量：
 *   BASE_URL       默认 http://127.0.0.1:8787/api/v1
 *   CP_TEST_D1_DIR 传给 wrangler --persist-to 的本地 D1 目录（T5 直接 SQL 塞孤儿考试、SQL 精确 SUM 断言用）
 *
 * 单独运行，不与 smoke 混跑（smoke 最后的限流用例会封 IP 15 分钟）。
 */
import { randomUUID } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const BASE = process.env.BASE_URL ?? 'http://127.0.0.1:8787/api/v1';
const D1_DIR = process.env.CP_TEST_D1_DIR ?? '';
const HERE = path.dirname(fileURLToPath(import.meta.url));
const WORKER_DIR = path.resolve(HERE, '..');

let pass = 0;
const failures = [];

function check(name, ok, detail = '') {
  if (ok) {
    pass++;
    console.log(`  ✓ ${name}`);
  } else {
    failures.push(`${name}${detail ? ' — ' + detail : ''}`);
    console.log(`  ✗ ${name}${detail ? ' — ' + detail : ''}`);
  }
}

async function call(method, pathSuffix, { body, token } = {}) {
  const res = await fetch(BASE + pathSuffix, {
    method,
    headers: {
      ...(body ? { 'content-type': 'application/json' } : {}),
      ...(token ? { authorization: `Bearer ${token}` } : {}),
    },
    body: body ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  let data = null;
  try {
    data = text ? JSON.parse(text) : null;
  } catch {
    data = text;
  }
  return { status: res.status, data };
}

/**
 * 在本地隔离 D1 的 SQLite 文件上直接执行 SQL（只用于测试前置构造和 SUM 精确核对）。
 * 用 Python 内置 sqlite3 直连（D1 本地库是 WAL 模式），绝不再起一个 wrangler 子进程——
 * 第二个 wrangler 会和正在跑的 wrangler dev 抢调试端口，把测试服务挤掉。
 * 环境变量 CP_TEST_D1_DIR 传 --persist-to 目录（推荐 cygpath -m 格式的正斜杠路径）。
 */
function findD1SqliteFile(dir) {
  const root = path.join(dir, 'v3', 'd1');
  if (!fs.existsSync(root)) throw new Error('找不到本地 D1 目录：' + root);
  const stack = [root];
  while (stack.length > 0) {
    const cur = stack.pop();
    for (const entry of fs.readdirSync(cur, { withFileTypes: true })) {
      const full = path.join(cur, entry.name);
      if (entry.isDirectory()) stack.push(full);
      else if (entry.isFile() && entry.name.endsWith('.sqlite') && !entry.name.includes('metadata')) return full;
    }
  }
  throw new Error('在 ' + root + ' 下没找到 D1 .sqlite 文件');
}

function d1Query(sql) {
  if (!D1_DIR) throw new Error('未设置 CP_TEST_D1_DIR，无法执行本地 D1 SQL 校验');
  const file = findD1SqliteFile(D1_DIR);
  const py = [
    'import sqlite3, json, sys',
    'c = sqlite3.connect(sys.argv[1], timeout=15)',
    'cur = c.execute(sys.argv[2])',
    'rows = cur.fetchall() if cur.description else []',
    'cols = [d[0] for d in cur.description] if cur.description else []',
    'c.commit(); c.close()',
    'print(json.dumps([dict(zip(cols, r)) for r in rows]))',
  ].join('\n');
  const out = execFileSync('python', ['-c', py, file, sql], { encoding: 'utf8', maxBuffer: 32 * 1024 * 1024 });
  return JSON.parse(out.trim() || '[]');
}

function d1Exec(sql) {
  d1Query(sql);
}

const uuid = () => randomUUID();
const now = Date.now();

/** 自建一个独立测试班：返回班主任全权 token + 另一个配对设备 token（模拟多设备 A/B）。 */
async function makeClass(label, studentNames) {
  const created = await call('POST', '/classes', {
    body: {
      name: `一致性测试-${label}-${uuid().slice(0, 6)}`,
      ownerName: '测试班主任',
      ownerPin: '654321',
      recoveryCode: `REC-${label}-${uuid().slice(0, 4)}`,
      kind: 'board',
    },
  });
  if (created.status !== 201 || !created.data?.access) {
    throw new Error(`建测试班失败：${created.status} ${JSON.stringify(created.data)}`);
  }
  const access = created.data.access;
  const code = created.data.code;
  const paired = await call('POST', '/pair', {
    body: { code, secret: '654321', kind: 'desk', deviceLabel: `配对设备-${label}` },
  });
  if (paired.status !== 200 || !paired.data?.access) {
    throw new Error(`配对第二台设备失败：${paired.status} ${JSON.stringify(paired.data)}`);
  }

  const p1 = uuid();
  const pr = await call('POST', '/periods', {
    token: access,
    body: { period: { id: p1, name: '第 1 周期', termKey: '2026-AUT', startAt: now - 10000, status: 'active', createdAt: now - 10000 } },
  });
  if (pr.status !== 200) throw new Error(`建首个周期失败：${pr.status} ${JSON.stringify(pr.data)}`);

  const studentIds = [];
  for (const [i, name] of studentNames.entries()) {
    const id = uuid();
    studentIds.push(id);
    const sr = await call('POST', '/students', {
      token: access,
      body: { action: 'upsert', student: { id, name, seatNo: i + 1, active: true, rev: 1, createdAt: now, updatedAt: now } },
    });
    if (sr.status !== 200 || sr.data?.applied !== true) {
      throw new Error(`建学生失败：${sr.status} ${JSON.stringify(sr.data)}`);
    }
  }
  return { access, accessB: paired.data.access, p1, studentIds, code };
}

async function pushExam(token, exam, scores, action = 'upsert') {
  return call('POST', '/exams', { token, body: { action, exam, scores } });
}

async function pushEntries(token, items) {
  return call('POST', '/entries', { token, body: { entries: items } });
}

function mkEntry(periodId, studentId, delta, tag) {
  const t = now;
  return {
    id: uuid(),
    batchId: uuid(),
    periodId,
    studentId,
    ruleId: null,
    ruleLabel: tag ?? '测试加减分',
    ruleDeltaDefault: null,
    delta,
    source: 'custom',
    operatorId: 'test-op',
    operatorName: '测试老师',
    identifyMethod: 'desk',
    occurredAt: t,
    createdAt: t,
  };
}

async function pullAll(token) {
  // 翻页拉全量，避免一次 limit 截断
  let since = 0;
  const acc = { exams: [], exam_scores: [], entries: [], deleted: { exams: [], exam_scores: [] }, next: 0 };
  for (let i = 0; i < 50; i++) {
    const r = await call('GET', `/sync?since=${since}&limit=500`, { token });
    if (r.status !== 200) throw new Error(`拉取失败 ${r.status} ${JSON.stringify(r.data)}`);
    const d = r.data;
    acc.exams.push(...(d.exams ?? []));
    acc.exam_scores.push(...(d.exam_scores ?? []));
    acc.entries.push(...(d.entries ?? []));
    acc.deleted.exams.push(...(d.deleted?.exams ?? []));
    acc.deleted.exam_scores.push(...(d.deleted?.exam_scores ?? []));
    acc.next = d.next;
    since = d.next;
    if (!d.hasMore) break;
  }
  return acc;
}

/** 分页增量拉一段游标区间（合并多页）。 */
async function pullRange(token, fromSeq) {
  let since = fromSeq;
  const acc = { exams: [], exam_scores: [], entries: [], deleted: { exams: [], exam_scores: [] }, next: since };
  for (let i = 0; i < 50; i++) {
    const r = await call('GET', `/sync?since=${since}&limit=500`, { token });
    if (r.status !== 200) throw new Error(`增量拉取失败 ${r.status}`);
    const d = r.data;
    acc.exams.push(...(d.exams ?? []));
    acc.exam_scores.push(...(d.exam_scores ?? []));
    acc.entries.push(...(d.entries ?? []));
    acc.deleted.exams.push(...(d.deleted?.exams ?? []));
    acc.deleted.exam_scores.push(...(d.deleted?.exam_scores ?? []));
    acc.next = d.next;
    since = d.next;
    if (!d.hasMore) break;
  }
  return acc;
}

console.log('\nT1 删考试墓碑（deleted.exams 下发，正文不下发）');
const A = await makeClass('A', ['甲一', '乙二', '丙三']);
const B = await makeClass('B', ['别班甲', '别班乙']);

const examE = uuid();
const mkScores2 = (s1, s2) => [
  { studentId: s1, score: 88, absent: false },
  { studentId: s2, score: 91, absent: false },
];
const pushE1 = await pushExam(A.access, { id: examE, periodId: A.p1, name: 'T1测试考', fullScore: 100, importedAt: now }, mkScores2(A.studentIds[0], A.studentIds[1]));
check('T1 初始推考试成功', pushE1.status === 200, `${pushE1.status} ${JSON.stringify(pushE1.data)}`);

const cursorBeforeDel = (await call('GET', '/sync?since=0&limit=1', { token: A.accessB })).data?.next ?? 0;
// 用 A 设备当前游标作为删除前的增量起点：先让 A 拉到自己刚推的游标位置
const preDelAll = await pullAll(A.accessB);
const cursorAtKnown = preDelAll.next;
const delE1 = await call('POST', '/exams', { token: A.access, body: { action: 'delete', id: examE } });
check('T1 删除考试接口返回 200', delE1.status === 200, `${delE1.status}`);

const afterDelInc = await pullRange(A.accessB, cursorAtKnown);
check('T1 增量拉取正文不含已删考试 E', !afterDelInc.exams.some((e) => e.id === examE));
check('T1 增量拉取 deleted.exams 精确包含 E', (afterDelInc.deleted.exams ?? []).includes(examE), JSON.stringify(afterDelInc.deleted));
const afterDelFull = await pullAll(A.accessB);
check('T1 全新 since=0 拉取也不含已删考试 E（正文与墓碑都不复活）',
  !afterDelFull.exams.some((e) => e.id === examE));

console.log('\nT2 防复活 + 跨班撞 exam.id 拦截');
const lateUpsert = await pushExam(A.accessB, { id: examE, periodId: A.p1, name: '迟到旧修改', fullScore: 100, importedAt: now + 5 }, mkScores2(A.studentIds[0], A.studentIds[1]));
check('T2 已删考试被迟到 upsert 拒绝回 409 exam_deleted', lateUpsert.status === 409 && lateUpsert.data?.error === 'exam_deleted', `${lateUpsert.status} ${JSON.stringify(lateUpsert.data)}`);
const stillGone = await pullAll(A.accessB);
check('T2 拒绝复活后考试仍不存在', !stillGone.exams.some((e) => e.id === examE));

const sharedExamId = uuid();
await pushExam(A.access, { id: sharedExamId, periodId: A.p1, name: '甲班原考试', fullScore: 100, importedAt: now }, mkScores2(A.studentIds[0], A.studentIds[1]));
const crossClassCollision = await pushExam(B.access, { id: sharedExamId, periodId: B.p1, name: '乙班撞号考试', fullScore: 100 }, mkScores2(B.studentIds[0], B.studentIds[1]));
check('T2 跨班撞同一 exam.id 回 409（不覆盖原班考试）', crossClassCollision.status === 409 && crossClassCollision.data?.error !== 'unknown_period', `${crossClassCollision.status} ${JSON.stringify(crossClassCollision.data)}`);
const origExamScores = d1Query(`SELECT student_id, score FROM exam_scores WHERE exam_id = '${sharedExamId}'`);
check('T2 跨班撞号后原班成绩分毫未变',
  origExamScores.length === 2 && origExamScores.every((r) => A.studentIds.includes(r.student_id)), JSON.stringify(origExamScores));
// 普通同周期未删考试的 upsert（改名/改分）不受影响
const normalUpdate = await pushExam(A.access, { id: sharedExamId, periodId: A.p1, name: '甲班原考试-改名', fullScore: 120, importedAt: now }, mkScores2(A.studentIds[0], A.studentIds[1]));
check('T2 本班正常重导/改名不受防复活拦截', normalUpdate.status === 200, `${normalUpdate.status}`);

console.log('\nT3 重导减人写 exam_scores 删除墓碑');
const examT3 = uuid();
await pushExam(A.access, { id: examT3, periodId: A.p1, name: 'T3减人考', fullScore: 100, importedAt: now }, mkScores2(A.studentIds[0], A.studentIds[1]));
const t3Cursor = (await pullAll(A.accessB)).next;
const reimportFewer = await pushExam(A.access, { id: examT3, periodId: A.p1, name: 'T3减人考', fullScore: 100, importedAt: now + 10 }, [
  { studentId: A.studentIds[0], score: 95, absent: false },
]);
check('T3 重导只剩一名学生返回 200', reimportFewer.status === 200, `${reimportFewer.status}`);
const t3Inc = await pullRange(A.accessB, t3Cursor);
check('T3 增量拉取 exam_scores 里只剩甲', t3Inc.exam_scores.filter((s) => s.exam_id === examT3).length === 1 && t3Inc.exam_scores.some((s) => s.exam_id === examT3 && s.student_id === A.studentIds[0]));
check('T3 增量拉取 deleted.exam_scores 精确含 exam:乙', (t3Inc.deleted.exam_scores ?? []).includes(`${examT3}:${A.studentIds[1]}`), JSON.stringify(t3Inc.deleted.exam_scores));

console.log('\nT4 /exams 外键归属校验');
const badPeriod = await pushExam(A.access, { id: uuid(), periodId: uuid(), name: '不存在周期考', fullScore: 100 }, mkScores2(A.studentIds[0], A.studentIds[1]));
check('T4 不存在的 periodId 回 422 unknown_period（非 500）', badPeriod.status === 422 && badPeriod.data?.error === 'unknown_period', `${badPeriod.status} ${JSON.stringify(badPeriod.data)}`);

const crossPeriodExamId = uuid();
const crossPeriod = await pushExam(A.access, { id: crossPeriodExamId, periodId: B.p1, name: '引用乙班周期的考试', fullScore: 100 }, mkScores2(A.studentIds[0], A.studentIds[1]));
check('T4 引用乙班 periodId 回 422 unknown_period', crossPeriod.status === 422 && crossPeriod.data?.error === 'unknown_period', `${crossPeriod.status} ${JSON.stringify(crossPeriod.data)}`);
const bPull = await pullAll(B.access);
const aPull = await pullAll(A.access);
check('T4 乙班与甲班拉取都看不到这条跨班考试',
  !bPull.exams.some((e) => e.id === crossPeriodExamId) && !aPull.exams.some((e) => e.id === crossPeriodExamId));

const examT4 = uuid();
await pushExam(A.access, { id: examT4, periodId: A.p1, name: 'T4原子性考', fullScore: 100 }, [{ studentId: A.studentIds[0], score: 77, absent: false }]);
const badStudent = await pushExam(A.access, { id: examT4, periodId: A.p1, name: 'T4原子性考', fullScore: 100 }, [
  { studentId: A.studentIds[0], score: 99, absent: false },
  { studentId: B.studentIds[0], score: 66, absent: false }, // 乙班的学生 id 混进甲班
]);
check('T4 scores 混入别班学生回 422 unknown_student', badStudent.status === 422 && badStudent.data?.error === 'unknown_student', `${badStudent.status} ${JSON.stringify(badStudent.data)}`);
const t4ScoresNow = d1Query(`SELECT student_id, score FROM exam_scores WHERE exam_id = '${examT4}'`);
check('T4 422 整批拒绝后原分数保持 77 未动',
  t4ScoresNow.length === 1 && Number(t4ScoresNow[0].score) === 77, JSON.stringify(t4ScoresNow));

console.log('\nT5 存量跨班孤儿考试在拉取端被屏蔽（正文与墓碑都不发）');
const orphanId = uuid();
const orphanPeriodId = B.p1; // 甲班 exam 挂上乙班 period_id
// 清掉 T1 残留游标无关：先给甲班塞一条正常考试变更作为同页其他正常变更对照
const normalSamePageId = uuid();
await pushExam(A.access, { id: normalSamePageId, periodId: A.p1, name: 'T5同页正常考', fullScore: 100 }, []);
const t5Start = (await pullAll(A.accessB)).next;
const aCid = cidOf(A.access);
// 直接用 SQL 把孤儿行和它的 changelog 塞进去（绕过新写入端校验，模拟历史存量脏数据）
d1Exec(`INSERT INTO exams (id, class_id, period_id, name, full_score, imported_at, deleted_at) VALUES ('${orphanId}', '${aCid}', '${orphanPeriodId}', '历史孤儿考', 100, ${now}, NULL)`);
d1Exec(`INSERT INTO changelog (class_id, entity, row_id, op, at) SELECT class_id, 'exams', id, 'upsert', ${now + 1} FROM exams WHERE id = '${orphanId}'`);

const t5Pull = await pullRange(A.accessB, t5Start);
check('T5 孤儿考试不出现在 out.exams', !t5Pull.exams.some((e) => e.id === orphanId));
check('T5 孤儿考试也不出现在 deleted.exams（不误删源头设备本地考试）', !(t5Pull.deleted.exams ?? []).includes(orphanId), JSON.stringify(t5Pull.deleted.exams));
const t5Full = await pullAll(A.accessB);
check('T5 全量拉取同样屏蔽孤儿且游标正常前进',
  !t5Full.exams.some((e) => e.id === orphanId) && t5Full.next > t5Start && Number.isFinite(t5Full.next));
check('T5 同批正常考试拉取不受影响', t5Full.exams.some((e) => e.id === normalSamePageId));

function cidOf(token) {
  // token JWT payload 里 cid 字段可直接解码，零额外请求
  const payload = JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString('utf8'));
  return payload.cid;
}

console.log('\nT6 trim 清理旧周期不误发墓碑');
// 用独立 C 班造 6 个周期触发 trim（保留 4 个），把最早周期的考试挂进 changelog 区间前
const C = await makeClass('C', ['丙一', '丙二']);
const cPeriods = [C.p1];
let examInOldest = uuid();
await pushExam(C.access, { id: examInOldest, periodId: C.p1, name: '第1周期旧考', fullScore: 100 }, [{ studentId: C.studentIds[0], score: 80, absent: false }]);
for (let i = 2; i <= 6; i++) {
  const pid = uuid();
  const rp = await call('POST', '/periods', {
    token: C.access,
    body: { action: 'rollover', period: { id: pid, name: `第 ${i} 周期`, termKey: '2026-AUT', startAt: now + i * 60000, status: 'active', createdAt: now + i * 60000 } },
  });
  if (rp.status !== 200) throw new Error(`C 班 rollover 第 ${i} 期失败：${rp.status} ${JSON.stringify(rp.data)}`);
  cPeriods.push(pid);
  if (i < 6) {
    await pushExam(C.access, { id: uuid(), periodId: pid, name: `第${i}期考试`, fullScore: 100 }, []);
  }
}
const oldestDropped = !cPeriods.slice(0, 2).some((pid) => d1Query(`SELECT id FROM periods WHERE id = '${pid}'`).length > 0);
check('T6 6 个周期后最早的周期已被 trim 物理清除', oldestDropped, cPeriods.map((p) => d1Query(`SELECT id FROM periods WHERE id='${p}'`).length));
const cCid = cidOf(C.access);
const oldestChangelogLeft = d1Query(`SELECT row_id FROM changelog WHERE class_id = '${cCid}' AND entity = 'exams' AND row_id = '${examInOldest}'`);
const cFull = await pullAll(C.access);
check('T6 被 trim 的旧考试不在正文，也不在 deleted.exams / deleted.exam_scores（不发墓碑）',
  !cFull.exams.some((e) => e.id === examInOldest) &&
  !(cFull.deleted.exams ?? []).includes(examInOldest) &&
  !(cFull.deleted.exam_scores ?? []).some((k) => k.startsWith(`${examInOldest}:`)) &&
  oldestChangelogLeft.length === 0);

console.log('\nT7 结转并发与重试幂等（迟到流水落旧周期严格抹平为 0）');
const D = await makeClass('D', ['丁一', '丁二', '丁三']);
await pushEntries(D.access, [
  mkEntry(D.p1, D.studentIds[0], 10, '初始加分'),
  mkEntry(D.p1, D.studentIds[1], 6, '初始加分'),
]);
const d2 = uuid();
await call('POST', '/periods', {
  token: D.access,
  body: { action: 'rollover', period: { id: d2, name: 'D 第 2 周期', termKey: '2026-AUT', startAt: now + 60000, status: 'active', createdAt: now + 60000 } },
});

// 12 路并发向已归档的 D.p1 补推不同 entry（每路 1 条 +7），模拟多台旧设备同时补推
const lateBatches = Array.from({ length: 12 }, () => [mkEntry(D.p1, D.studentIds[0], 7, '迟到补推')]);
const concurrentRes = await Promise.all(lateBatches.map((b) => pushEntries(D.access, b)));
check('T7 并发 12 路迟到补推全部返回 200', concurrentRes.every((r) => r.status === 200), concurrentRes.map((r) => r.status).join(','));

// 同一批再原样重传 3 次（inserted 必须为 0）
const replayResults = [];
for (let k = 0; k < 3; k++) replayResults.push(await pushEntries(D.access, lateBatches[0]));
check('T7 原样重传 3 次 inserted=0', replayResults.every((r) => r.status === 200 && r.data?.inserted === 0), JSON.stringify(replayResults.map((r) => r.data)));

const sumsByStudent = d1Query(
  `SELECT student_id, SUM(delta) AS total FROM entries WHERE period_id = '${D.p1}' GROUP BY student_id ORDER BY student_id`,
);
check('T7 归档周期每人 SUM(delta) 严格等于 0（无双重抹平负数）',
  sumsByStudent.length === 2 && sumsByStudent.every((r) => Number(r.total) === 0), JSON.stringify(sumsByStudent));

const coRowsBefore = Number(d1Query(`SELECT COUNT(*) AS n FROM entries WHERE period_id = '${D.p1}' AND operator_id = 'carry-over'`)[0]?.n ?? 0);
// 再推一笔新的迟到流水，确认只补新增差额、不重复抹平
await pushEntries(D.access, [mkEntry(D.p1, D.studentIds[1], 4, '第二次迟到')]);
const sumsAfter2 = d1Query(`SELECT student_id, SUM(delta) AS total FROM entries WHERE period_id = '${D.p1}' GROUP BY student_id ORDER BY student_id`);
check('T7 再补一笔后每人合计仍为 0（自愈幂等）', sumsAfter2.every((r) => Number(r.total) === 0), JSON.stringify(sumsAfter2));
const coRowsAfter = Number(d1Query(`SELECT COUNT(*) AS n FROM entries WHERE period_id = '${D.p1}' AND operator_id = 'carry-over'`)[0]?.n ?? 0);
// 3 次纯重传在上方 sumsByStudent 前已执行过：这里再用纯重传单独核一次行数不增长
await Promise.all([pushEntries(D.access, lateBatches[0]), pushEntries(D.access, lateBatches[0])]);
const coRowsFinal = Number(d1Query(`SELECT COUNT(*) AS n FROM entries WHERE period_id = '${D.p1}' AND operator_id = 'carry-over'`)[0]?.n ?? 0);
check('T7 纯重传不新增任何结转负分行，新补流水只多 1 条差额结转行',
  coRowsBefore >= 3 && coRowsAfter === coRowsBefore + 1 && coRowsFinal === coRowsAfter,
  `before=${coRowsBefore} after=${coRowsAfter} final=${coRowsFinal}`);

// 验证新增结转行都写了 changelog（其他设备增量拉取能拿到这些负分行）
const cidD = cidOf(D.access);
const missingCoChangelog = d1Query(
  `SELECT COUNT(*) AS n FROM entries e WHERE e.class_id = '${cidD}' AND e.operator_id = 'carry-over'
    AND NOT EXISTS (SELECT 1 FROM changelog c WHERE c.class_id = e.class_id AND c.entity = 'entries' AND c.row_id = e.id)`,
)[0]?.n ?? -1;
check('T7 所有结转行都有对应 changelog（多设备增量可拉到）', Number(missingCoChangelog) === 0, `missing=${missingCoChangelog}`);

console.log('\nT8 结转与 trim 顺序 + reset 同 token 重提 409 不重复结转');
const E = await makeClass('E', ['戊一']);
let lastPE = E.p1;
for (let i = 2; i <= 5; i++) {
  const pid = uuid();
  await pushEntries(E.access, [mkEntry(lastPE, E.studentIds[0], 9, '跨期积分')]);
  await call('POST', '/periods', {
    token: E.access,
    body: { action: 'rollover', period: { id: pid, name: `E 第 ${i} 期`, termKey: '2026-AUT', startAt: now + i * 120000, status: 'active', createdAt: now + i * 120000 } },
  });
  lastPE = pid;
}
const reqReset = await call('POST', '/periods/reset', { token: E.access, body: { phase: 'request' } });
const resetToken = reqReset.data?.token;
const newPeriodId = uuid();
const commitBody = { phase: 'commit', token: resetToken, period: { id: newPeriodId, name: 'E 重置后新周期', termKey: '2026-WIN', startAt: now + 900000 } };
const commit1 = await call('POST', '/periods/reset', { token: E.access, body: commitBody });
const commit2 = await call('POST', '/periods/reset', { token: E.access, body: commitBody });
check('T8 reset commit 第一次 200、同 token 重提 409 already_committed',
  commit1.status === 200 && commit2.status === 409 && commit2.data?.error === 'already_committed',
  `first=${commit1.status} second=${commit2.status} ${JSON.stringify(commit2.data)}`);

const eCid = cidOf(E.access);
const nonZeroArchived = d1Query(
  `SELECT p.id, SUM(e.delta) AS total FROM periods p JOIN entries e ON e.period_id = p.id AND e.class_id = p.class_id
   WHERE p.class_id = '${eCid}' AND p.status <> 'active' GROUP BY p.id HAVING SUM(e.delta) <> 0`,
);
check('T8 保留窗口内所有已归档周期结转后合计都为 0', nonZeroArchived.length === 0, JSON.stringify(nonZeroArchived));
const eActiveCount = d1Query(`SELECT COUNT(*) AS n FROM periods WHERE class_id = '${eCid}' AND status = 'active'`)[0]?.n ?? 0;
check('T8 reset 后本班恰好 1 个 active 周期且就是新周期', Number(eActiveCount) === 1 && d1Query(`SELECT id FROM periods WHERE class_id = '${eCid}' AND status = 'active'`)[0]?.id === newPeriodId);

console.log(`\n一致性专项结果：通过 ${pass} 项，失败 ${failures.length} 项`);
if (failures.length > 0) {
  console.error('失败明细：\n' + failures.join('\n'));
  process.exit(1);
}
