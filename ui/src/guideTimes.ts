const HALF_HOUR = 30 * 60_000;
/** Both guide views show three hours, starting on a whole or half hour. */
export const SLOTS = 6, SPAN = SLOTS * HALF_HOUR;

export const slotStart = (ms: number) => Math.floor(ms / HALF_HOUR) * HALF_HOUR;
export const slotsFrom = (from: number) => Array.from({length: SLOTS}, (_, i) => from + i * HALF_HOUR);

/** Where a show sits in the visible window, as percentages of the row width. */
export function placement(start: number, end: number, from: number, to: number) {
  const left = Math.max(start, from), right = Math.min(end, to);
  if (right <= left) return null;
  return {left: (left - from) / (to - from) * 100, width: (right - left) / (to - from) * 100, clippedStart: start < from};
}

const weekday = new Intl.DateTimeFormat(undefined, {weekday: 'long'});
const dayOf = (days: number, hour: number) => { const at = new Date(); at.setDate(at.getDate() + days); at.setHours(hour, 0, 0, 0); return at.getTime(); };

/** “Now”, “Tonight” and the next week, each with the time the guide opens at. */
export function dayChoices(now: number) {
  const tonight = dayOf(0, 19), choices = [{id: 'now', label: 'Now', from: slotStart(now)}];
  if (tonight > now) choices.push({id: 'tonight', label: 'Tonight', from: tonight});
  for (let day = 1; day <= 7; day++)
    choices.push({id: 'day-' + day, label: day === 1 ? 'Tomorrow' : weekday.format(dayOf(day, 12)), from: dayOf(day, 8)});
  return choices;
}
