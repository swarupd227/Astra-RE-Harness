/**
 * The sign-off dialog's citation check (backlog E24). It used to be a fixed green box saying "Every citation
 * resolves to a valid source line range" without looking. This reads every claim's citations and reports what can
 * be checked mechanically: that each range parses, exists in the file, and lies in the code unit. Whether the lines
 * say what the claim says is not checked here — that is the reviewer's job, and the dialog says so.
 */
export type CitationCheck = {
  /** Citations read. */
  total: number;
  /** "<claim id> L<range>" for ranges that do not parse or are not in the file. */
  invalid: string[];
  /** "<claim id> L<range>" for ranges outside the unit's own lines (often fine — a field, a caller — but look). */
  outsideUnit: string[];
};

type Range = [number, number];

function parse(lines: unknown): Range | null {
  const m = /^\s*L?(\d+)\s*(?:[-–]\s*L?(\d+))?\s*$/.exec(String(lines ?? ''));
  if (!m) return null;
  const a = Number(m[1]);
  const b = m[2] ? Number(m[2]) : a;
  return a >= 1 && b >= a ? [a, b] : null;
}

export function checkCitations(
  spec: Record<string, unknown> | null | undefined,
  unit: { lineStart: number; lineEnd: number },
  fileLineCount: number | null | undefined,
): CitationCheck {
  const out: CitationCheck = { total: 0, invalid: [], outsideUnit: [] };
  if (!spec) return out;
  for (const value of Object.values(spec)) {
    if (!Array.isArray(value)) continue;
    for (const claim of value) {
      if (!claim || typeof claim !== 'object') continue;
      const c = claim as { id?: unknown; citations?: unknown };
      if (!Array.isArray(c.citations)) continue;
      for (const cite of c.citations) {
        const text = (cite as { lines?: unknown })?.lines;
        out.total++;
        const label = `${String(c.id ?? '?')} L${String(text ?? '?')}`;
        const r = parse(text);
        if (!r || (fileLineCount && r[1] > fileLineCount)) out.invalid.push(label);
        else if (r[0] < unit.lineStart || r[1] > unit.lineEnd) out.outsideUnit.push(label);
      }
    }
  }
  return out;
}
