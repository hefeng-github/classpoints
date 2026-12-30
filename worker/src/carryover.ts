/**
 * 旧周期分数结转清零：让"累计积分"回到只剩当前周期。
 *
 * 为什么需要它：仍在教室使用的 1.3.13 总评用的是 `CumulativeTotals()`（所有周期相加），
 * 而老师的口径是"总评只看这个周期"。云端没有"总评"这个字段，唯一能左右它的
 * 就是 entries —— 于是在一个旧周期里给每个学生补一条等额负分，把那一桶抹平。
 *
 * 实现方式（同事务集合式 SQL）：
 * 这些语句直接拼进调用方写业务流水 / 归档周期的同一个 `DB.batch` 里，排在业务写入与周期状态更新之后执行：
 *   - 原子：任何一条失败整批回滚，不再出现"流水入库了但结转没跑"；
 *   - 幂等自愈：HAVING SUM(delta) <> 0 保证抹平后 SUM=0 不再插第二遍；重试 inserted=0 也照跑，
 *     之前漏抹的会在这次顺手补齐，并发补推靠 D1 写事务串行化读到最新 SUM，不会双重抹平。
 * 等教室里的 1.3.13 全部升级到 ≥1.3.14 新口径包之后，才能把 CARRYOVER_OLD_PERIODS 设为 "0"。
 */
import type { Env } from './types';
import { chunk } from './util';

/** 结转行的标记，明细里老师和排查都靠这两个字段认。 */
const LABEL = '周期重置';
const NOTE = '上一周期的分数已结转清零，不计入总评';
const OPERATOR_ID = 'carry-over';
const OPERATOR_NAME = '系统';

export function carryOverEnabled(env: Env): boolean {
  return (env.CARRYOVER_OLD_PERIODS ?? '1') !== '0';
}

/**
 * 生成「插结转负分行 + 给新插结转行补 changelog」的 SQL 语句块。
 * @param periodIds 指定要抹平的周期 id 列表；传 `null` 表示本班所有 `status <> 'active'` 的周期（换周期/重置用）。
 * 显式 id 列表按 ≤80 个分块（每块两条语句，语句下标按顺序成对排列）。
 */
export function carryOverStmts(
  env: Env,
  classId: string,
  periodIds: string[] | null,
  at: number,
): D1PreparedStatement[] {
  if (!carryOverEnabled(env)) return [];

  const out: D1PreparedStatement[] = [];
  const blocks = periodIds === null
    ? [null]
    : chunk([...new Set(periodIds.filter((v) => typeof v === 'string' && v.length > 0))], 80);

  for (const block of blocks) {
    const inSql = block === null ? '' : `AND e.period_id IN (${block.map(() => '?').join(',')})`;
    const bindArgs: unknown[] = block === null ? [at, at, classId, classId] : [at, at, classId, ...block, classId];

    // 参数顺序严格对应 SQL 里的 ? 位置：
    // occurred_at=?, created_at=?, e.class_id=?, [e.period_id IN (...)?,] 子查询 periods.class_id=?
    const insertSql = `INSERT INTO entries
  (id, class_id, batch_id, period_id, student_id, rule_id, rule_label, rule_delta_default,
   delta, source, note, note_template_id, capped, over_cap, operator_id, operator_name,
   identify_method, occurred_at, created_at, reverses_entry_id)
SELECT 'co_' || lower(hex(randomblob(15))),
       e.class_id, 'carry:' || e.period_id, e.period_id, e.student_id,
       NULL, '${LABEL}', NULL, -SUM(e.delta),
       'custom', '${NOTE}', NULL, 0, 0, '${OPERATOR_ID}', '${OPERATOR_NAME}',
       NULL, ?, ?, NULL
  FROM entries e
 WHERE e.class_id = ?
   ${inSql}
   AND e.period_id IN (SELECT id FROM periods WHERE class_id = ? AND status <> 'active')
 GROUP BY e.period_id, e.student_id
HAVING SUM(e.delta) <> 0`;

    out.push(
      env.DB.prepare(insertSql).bind(...bindArgs),
      env.DB.prepare(
        `INSERT INTO changelog (class_id, entity, row_id, op, at)
SELECT e.class_id, 'entries', e.id, 'upsert', ?
  FROM entries e
 WHERE e.class_id = ? AND e.operator_id = '${OPERATOR_ID}' AND e.occurred_at = ?
   AND NOT EXISTS (
     SELECT 1 FROM changelog c
      WHERE c.class_id = e.class_id AND c.entity = 'entries' AND c.row_id = e.id
   )`,
      ).bind(at, classId, at),
    );
  }

  return out;
}
