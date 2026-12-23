// Zero-dependency Claude Code statusLine bridge for DeckHost.
// Mirrors safe rate-limit/usage fields (never prompts or file paths) to %LOCALAPPDATA%\DeckHost\claude-limits.json
// and prints a compact 1-line summary for the terminal status bar.
import fs from 'node:fs';
import path from 'node:path';

let raw = '';
process.stdin.setEncoding('utf8');
for await (const chunk of process.stdin) raw += chunk;

let data = null;
try { data = JSON.parse(raw); } catch { process.exit(0); }
if (!data || typeof data !== 'object') process.exit(0);

const safe = {
  updatedAt: Date.now(),
  plan: typeof data.plan === 'string' ? data.plan.slice(0, 32)
    : (data.subscription && typeof data.subscription.type === 'string' ? data.subscription.type.slice(0, 32) : null),
  model: data.model && typeof data.model === 'object'
    ? (data.model.display_name || data.model.id || null)
    : (typeof data.model === 'string' ? data.model : null),
  rate_limits: data.rate_limits && typeof data.rate_limits === 'object' ? data.rate_limits : null,
  context_window: data.context_window && typeof data.context_window === 'object'
    ? {
        total_input_tokens: data.context_window.total_input_tokens ?? null,
        total_output_tokens: data.context_window.total_output_tokens ?? null,
        context_window_size: data.context_window.context_window_size ?? null,
        used_percentage: data.context_window.used_percentage ?? null
      }
    : null,
  cost: data.cost && typeof data.cost === 'object'
    ? { total_cost_usd: typeof data.cost.total_cost_usd === 'number' ? data.cost.total_cost_usd : null }
    : null
};

const base = process.env.LOCALAPPDATA;
if (base) {
  try {
    const dir = path.join(base, 'DeckHost');
    fs.mkdirSync(dir, { recursive: true });
    const out = path.join(dir, 'claude-limits.json');
    const tmp = out + '.tmp';
    fs.writeFileSync(tmp, JSON.stringify(safe), 'utf8');
    fs.renameSync(tmp, out);
  } catch { /* never break Claude Code's status bar */ }
}

const parts = [];
if (safe.model) parts.push(String(safe.model));
const rl = safe.rate_limits;
if (rl && rl.five_hour && typeof rl.five_hour.used_percentage === 'number')
  parts.push(`5h ${Math.round(rl.five_hour.used_percentage)}%`);
if (rl && rl.seven_day && typeof rl.seven_day.used_percentage === 'number')
  parts.push(`7d ${Math.round(rl.seven_day.used_percentage)}%`);
if (parts.length > 0) process.stdout.write(parts.join(' · '));
