// Live card for a FlowDesk desktop run, shown in Agent Chat UI under the message that started it.
// LangGraph bundles this file (langgraph.json -> "ui") and the chat loads it by component name.
import React, { useState } from "react";

type Step = { step: number; thoughts: string[]; actions: string[]; screenshot: string | null };
type Question = { kind: "approval" | "question"; prompt: string; screenshot: string | null };
type Answer = { prompt?: string; kind: string; text?: string };

export type FlowDeskDesktopRunProps = {
  taskId: string;
  computer: string;
  instructions: string;
  status: "starting" | "running" | "waiting" | "succeeded" | "failed" | "cancelled";
  latestScreenshot: string | null;
  steps: Step[];
  hiddenSteps: number;
  notes: string[];
  question: Question | null;
  answers: Answer[];
  summary: string | null;
};

const STATUS: Record<FlowDeskDesktopRunProps["status"], { label: string; fg: string; bg: string }> = {
  starting: { label: "Starting", fg: "#3b4a63", bg: "#e8edf5" },
  running: { label: "Working", fg: "#1d4ed8", bg: "#e3ecff" },
  waiting: { label: "Waiting for you", fg: "#92400e", bg: "#fdf0d5" },
  succeeded: { label: "Done", fg: "#166534", bg: "#dcf3e4" },
  failed: { label: "Failed", fg: "#991b1b", bg: "#fbe2e2" },
  cancelled: { label: "Stopped", fg: "#4b5563", bg: "#eceef1" },
};

const font = 'ui-sans-serif, system-ui, -apple-system, "Segoe UI", Roboto, sans-serif';

const s = {
  card: { fontFamily: font, border: "1px solid #dfe3ea", borderRadius: 12, background: "#fff", overflow: "hidden", maxWidth: 720, margin: "8px 0", color: "#1f2937" },
  header: { display: "flex", alignItems: "center", justifyContent: "space-between", gap: 12, padding: "10px 14px", borderBottom: "1px solid #eef0f4" },
  title: { fontSize: 14, fontWeight: 600 },
  sub: { fontSize: 12, color: "#6b7280", marginTop: 2 },
  pill: (fg: string, bg: string) => ({ fontSize: 12, fontWeight: 600, color: fg, background: bg, borderRadius: 999, padding: "3px 10px", whiteSpace: "nowrap" as const }),
  screen: { display: "block", width: "100%", background: "#0f172a", borderBottom: "1px solid #eef0f4" },
  body: { padding: "10px 14px", fontSize: 13, lineHeight: 1.45 },
  banner: { background: "#fdf6e7", border: "1px solid #f4dfb0", borderRadius: 8, padding: "8px 10px", margin: "10px 14px 0", fontSize: 13 },
  summary: { borderRadius: 8, padding: "8px 10px", margin: "10px 14px 0", fontSize: 13, background: "#f6f7f9" },
  toggle: { background: "none", border: "none", padding: 0, color: "#1d4ed8", cursor: "pointer", fontSize: 13, fontFamily: font },
  step: { display: "grid", gridTemplateColumns: "28px 1fr 96px", gap: 10, padding: "8px 0", borderTop: "1px solid #f1f3f6" },
  num: { fontSize: 12, color: "#9ca3af", fontVariantNumeric: "tabular-nums" as const, paddingTop: 1 },
  thought: { color: "#374151", margin: "0 0 4px" },
  action: { color: "#4b5563", fontFamily: "ui-monospace, SFMono-Regular, Menlo, monospace", fontSize: 12, margin: "2px 0" },
  thumb: { width: 96, borderRadius: 4, border: "1px solid #e5e7eb", display: "block" },
};

function Dot({ active }: { active: boolean }) {
  return (
    <span
      style={{
        display: "inline-block", width: 8, height: 8, borderRadius: 999, marginRight: 8,
        background: active ? "#2563eb" : "#cbd5e1",
        animation: active ? "flowdesk-pulse 1.2s ease-in-out infinite" : undefined,
      }}
    />
  );
}

export function FlowDeskDesktopRun(props: FlowDeskDesktopRunProps) {
  const [showSteps, setShowSteps] = useState(false);
  const status = STATUS[props.status] ?? STATUS.running;
  const active = props.status === "running" || props.status === "starting";
  const steps = props.steps ?? [];
  const lastStep = steps.length ? steps[steps.length - 1] : null;
  const latestThought = [...steps].reverse().flatMap((x) => x.thoughts.slice(-1))[0];
  const latestAction = lastStep?.actions[lastStep.actions.length - 1];

  return (
    <div style={s.card}>
      <style>{"@keyframes flowdesk-pulse{0%,100%{opacity:1}50%{opacity:.3}}"}</style>
      <div style={s.header}>
        <div>
          <div style={s.title}>
            <Dot active={active} />
            FlowDesk on {props.computer}
          </div>
          <div style={s.sub}>{steps.length ? `Step ${lastStep?.step}` : "Getting ready"}</div>
        </div>
        <span style={s.pill(status.fg, status.bg)}>{status.label}</span>
      </div>

      {props.latestScreenshot && (
        <a href={props.latestScreenshot} target="_blank" rel="noreferrer" title="Open full size">
          <img src={props.latestScreenshot} alt="What FlowDesk sees" style={s.screen} />
        </a>
      )}

      {props.question && (
        <div style={s.banner}>
          <strong>{props.question.kind === "approval" ? "Approval needed: " : "Question: "}</strong>
          {props.question.prompt}
          <div style={{ color: "#92400e", marginTop: 4, fontSize: 12 }}>Answer in the panel below. FlowDesk is waiting.</div>
        </div>
      )}

      {props.summary && !active && props.status !== "waiting" && (
        <div style={s.summary}>
          <strong>{status.label}. </strong>
          {props.summary}
        </div>
      )}

      <div style={s.body}>
        {active && (latestThought || latestAction) && (
          <div style={{ marginBottom: 8 }}>
            {latestThought && <p style={s.thought}>{latestThought}</p>}
            {latestAction && <p style={s.action}>{latestAction}</p>}
          </div>
        )}

        {props.answers?.length > 0 && (
          <div style={{ marginBottom: 8, color: "#4b5563" }}>
            {props.answers.map((a, i) => (
              <div key={i}>
                You {a.kind === "approved" ? "approved" : a.kind === "rejected" ? "declined" : a.kind === "dismissed" ? "stopped the task at" : "answered"}
                {a.prompt ? ` "${a.prompt}"` : ""}
                {a.text ? `: ${a.text}` : ""}
              </div>
            ))}
          </div>
        )}

        {steps.length > 0 && (
          <button style={s.toggle} onClick={() => setShowSteps(!showSteps)}>
            {showSteps ? "Hide steps" : `Show all steps (${steps.length + (props.hiddenSteps || 0)})`}
          </button>
        )}

        {showSteps && (
          <div style={{ marginTop: 6 }}>
            {props.hiddenSteps > 0 && <div style={{ ...s.sub, padding: "4px 0" }}>{props.hiddenSteps} earlier steps not shown</div>}
            {steps.map((step) => (
              <div key={step.step} style={s.step}>
                <div style={s.num}>{step.step}</div>
                <div>
                  {step.thoughts.map((t, i) => <p key={`t${i}`} style={s.thought}>{t}</p>)}
                  {step.actions.map((a, i) => <p key={`a${i}`} style={s.action}>{a}</p>)}
                  {!step.thoughts.length && !step.actions.length && <span style={s.sub}>{step.step === 0 ? "Starting screen" : ""}</span>}
                </div>
                <div>
                  {step.screenshot && (
                    <a href={step.screenshot} target="_blank" rel="noreferrer">
                      <img src={step.screenshot} alt={`Screen after step ${step.step}`} style={s.thumb} />
                    </a>
                  )}
                </div>
              </div>
            ))}
            {props.notes?.length > 0 && (
              <div style={{ ...s.sub, marginTop: 6 }}>{props.notes.join(" · ")}</div>
            )}
          </div>
        )}
      </div>
    </div>
  );
}

export default {
  flowdesk_desktop_run: FlowDeskDesktopRun,
  aura_desktop_run: FlowDeskDesktopRun, // cards saved in chats from before the rename to FlowDesk
};
