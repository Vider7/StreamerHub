import React, { useEffect, useMemo, useRef } from "react";
import { QRCodeSVG } from "qrcode.react";
import { useHub, TrackResultShape, Track, TrackNote, Music, UpdateInfo, AppInfo, AccountInfo } from "./hub";
import { fmt, fmtClock } from "./format";
import { cvdPalette, resolveCvd, seenAs, isHex6 } from "./cvd";

type StripDrag = { draggable: boolean; onDragStart: (e: React.DragEvent) => void; onDragEnd: (e: React.DragEvent) => void; title: string };

// Remote client (phone on the LAN): anything but loopback. Remotes get the
// trimmed chrome - no setup wizard, update chip, or server tabs. The PC stays
// the main man.
const IS_REMOTE = !["localhost", "127.0.0.1", "[::1]", ""].includes(window.location.hostname);

// Chat !volume bounds. Mirrors CommandEngine.VolumeMin/Max on the server.
const CHAT_VOL_MIN = 5;
const CHAT_VOL_MAX = 50;

const M_PANELS = [
  { id: "C", name: "chat" },
  { id: "S", name: "stats" },
  { id: "M", name: "music" },
];

const KNOWN_THEMES = new Set(["amber", "rose", "mint", "violet", "blue", "rgb", "custom"]);

// All tabs on all screens: remotes read/write the same server state.
const SETTING_TABS = (["music", "chat", "themes", "network", "updates", "logs", "credits"] as const);

let dragGhost: HTMLElement | null = null;
let dragKind: "panel" | "queue" | null = null;

function moveLayout(order: string, from: string, to: string): string {
  const cur = order.toUpperCase().split("");
  const f = cur.indexOf(from);
  const t = cur.indexOf(to);
  if (f < 0 || t < 0 || f === t) return order;
  const tmp = cur[f];
  cur[f] = cur[t];
  cur[t] = tmp;
  return cur.join("");
}

type WhatsNewMap = { versions?: Record<string, string[]> };

function WhatsNewModal({ version, onClose }: { version: string; onClose: () => void }) {
  const [items, setItems] = React.useState<string[] | null>(null);
  React.useEffect(() => {
    let dead = false;
    fetch("./whatsnew.json", { cache: "no-store" })
      .then((r) => (r.ok ? r.json() : null))
      .then((data: WhatsNewMap | null) => {
        if (dead) return;
        const v = data?.versions ?? {};
        const list = v[version] ?? v["default"] ?? null;
        const clean = Array.isArray(list) ? list.map(String).filter((s) => s.trim().length > 0) : [];
        if (clean.length === 0) { onClose(); return; } // nothing to show -> don't stick pending
        setItems(clean);
      })
      .catch(() => { if (!dead) onClose(); }); // fail closed: don't stick pending
    return () => { dead = true; };
  }, [version, onClose]);
  return (
    <Overlay show={true} label="What's new" onBackdrop={onClose}>
      <div className="modal whatsnew-modal" onClick={(e) => e.stopPropagation()}>
        <div className="modal-head">
          <span className="modal-title">What's New!</span>
          <button className="modal-close" onClick={onClose} aria-label="close"><i className="fa-solid fa-xmark" aria-hidden="true" /></button>
        </div>
        <div className="modal-body">
          <p className="whatsnew-ver">v{version}</p>
          {!items ? <p className="hint">Loading...</p> : (
            <ul className="whatsnew-list">
              {items.map((it, i) => <li key={i}>{it}</li>)}
            </ul>
          )}
          <div className="modal-actions">
            <button className="btn" onClick={onClose}>Got it</button>
          </div>
        </div>
      </div>
    </Overlay>
  );
}

export default function App() {
  const { state, send, dismissWhatsNew } = useHub();
  const layout = state.layout || "CSM";
  const [over, setOver] = React.useState<string | null>(null);

  const pos = (ch: string) => {
    const i = layout.toUpperCase().indexOf(ch);
    return i < 0 ? 4 : i + 1;
  };

  const strip = (letter: string): StripDrag => ({
    // No rearranging on narrow screens: the burger owns navigation there,
    // and a draggable strip would hijack touch scrolling on long-press.
    draggable: !isNarrow,
    title: !isNarrow ? "drag to reorder panel" : "",
    onDragStart: (e) => {
      dragKind = "panel";
      e.dataTransfer.setData("text/plain", letter);
      e.dataTransfer.effectAllowed = "move";
      if (dragGhost) {
        dragGhost.remove();
        dragGhost = null;
      }
      const src = e.currentTarget as HTMLElement;
      const panel = src.closest(".panel") as HTMLElement | null;
      if (!panel) return;
      const ghost = document.createElement("div");
      ghost.className = "drag-ghost";
      ghost.textContent = panel.querySelector(".strip-title")?.textContent?.trim() || "panel";
      document.body.appendChild(ghost);
      dragGhost = ghost;
      e.dataTransfer.setDragImage(ghost, 24, 16);
    },
    onDragEnd: () => {
      dragKind = null;
      if (dragGhost) {
        dragGhost.remove();
        dragGhost = null;
      }
    },
  });

  const dropProps = (letter: string) => ({
    "data-letter": letter,
    onDragOver: (e: React.DragEvent<HTMLElement>) => {
      if (dragKind && dragKind !== "panel") return;
      e.preventDefault();
      e.dataTransfer.dropEffect = "move";
      if (over !== letter) setOver(letter);
    },
    onDragLeave: () => setOver((o) => (o === letter ? null : o)),
    onDrop: (e: React.DragEvent<HTMLElement>) => {
      if (dragKind && dragKind !== "panel") return;
      e.preventDefault();
      const from = e.dataTransfer.getData("text/plain");
      setOver(null);
      if (!from || from === letter) return;
      send({ type: "layout", order: moveLayout(layout, from, letter) });
    },
  });

  const appName = state.app?.name ?? "StreamerHub";

  const [theme, setTheme] = React.useState<string>(() => localStorage.getItem("sh.theme") ?? "amber");
  const [accent, setAccent] = React.useState<string>(() => localStorage.getItem("sh.accent") ?? "#ffffff");
  // Colorblind mode: display preference, synced to the server so the overlay follows.
  const [cbMode, setCbMode] = React.useState<string>(() => localStorage.getItem("sh.cbmode") ?? "off");
  const [settingsOpen, setSettingsOpen] = React.useState(false);
  const [wizSkip, setWizSkip] = React.useState(() => localStorage.getItem("sh.setup.skip") === "1");
  // Narrow screens (portrait and landscape phones, small windows) show one
  // panel at a time behind a burger menu. Matches the CSS stacking breakpoint.
  const [isNarrow, setIsNarrow] = React.useState(() => window.matchMedia("(max-width: 980px)").matches);
  const [mPanel, setMPanel] = React.useState<string>(() => {
    const p = localStorage.getItem("sh.mpanel") ?? "M";
    return p === "C" || p === "S" || p === "M" ? p : "M";
  });
  const [menuRender, setMenuRender] = React.useState(false);
  const [menuOn, setMenuOn] = React.useState(false);
  const menuTimer = React.useRef<number | undefined>(undefined);

  const openMenu = () => {
    if (menuTimer.current) window.clearTimeout(menuTimer.current);
    setMenuRender(true);
    requestAnimationFrame(() => requestAnimationFrame(() => setMenuOn(true)));
  };
  const closeMenu = () => {
    setMenuOn(false);
    if (menuTimer.current) window.clearTimeout(menuTimer.current);
    menuTimer.current = window.setTimeout(() => setMenuRender(false), 170);
  };

  React.useEffect(() => {
    if (!menuRender) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") closeMenu();
    };
    window.addEventListener("keydown", onKey);
    return () => {
      window.removeEventListener("keydown", onKey);
      if (menuTimer.current) window.clearTimeout(menuTimer.current);
    };
  }, [menuRender]);

  React.useEffect(() => {
    const mq = window.matchMedia("(max-width: 980px)");
    const on = () => setIsNarrow(mq.matches);
    mq.addEventListener("change", on);
    return () => mq.removeEventListener("change", on);
  }, []);

  const pickMPanel = (p: string) => {
    setMPanel(p);
    localStorage.setItem("sh.mpanel", p);
    closeMenu();
  };

  const stripC = useMemo(() => strip("C"), [isNarrow]);
  const stripS = useMemo(() => strip("S"), [isNarrow]);
  const stripM = useMemo(() => strip("M"), [isNarrow]);

  // One effect owns the color layer: theme accent (or custom picker) converted
  // through the CVD mode. Mode off = legacy behavior exactly.
  React.useEffect(() => {
    const root = document.documentElement;
    root.dataset.theme = theme;
    for (const k of ["--accent", "--accent-hover", "--accent-down", "--accent-ink", "--tw", "--tt", "--green", "--red"])
      root.style.removeProperty(k);
    document.getElementById("sh-cb-rgb")?.remove();
    if (cbMode === "off") {
      if (theme === "custom") {
        root.style.setProperty("--accent", accent);
        root.style.setProperty("--accent-hover", shade(accent, 22));
        root.style.setProperty("--accent-down", shade(accent, -18));
        root.style.setProperty("--accent-ink", readableInk(accent));
      }
      return;
    }
    const RGB_STOPS = ["#ff9f1c", "#ff5d7a", "#a06bff", "#56a6ff", "#3ddc97"];
    const p = cvdPalette(theme === "rgb" ? "#ff9f1c" : baseAccent(theme, accent), cbMode);
    root.style.setProperty("--tw", p.tw);
    root.style.setProperty("--tt", p.tt);
    root.style.setProperty("--green", p.ok);
    root.style.setProperty("--red", p.bad);
    if (theme !== "rgb") {
      root.style.setProperty("--accent", p.accent);
      root.style.setProperty("--accent-hover", p.hover);
      root.style.setProperty("--accent-down", p.down);
      root.style.setProperty("--accent-ink", readableInk(p.accent));
    } else {
      // The CSS animation drives --accent for rgb; override its keyframes with
      // converted stops. A later @keyframes definition wins over index.css.
      const s = RGB_STOPS.map((stop) => resolveCvd(stop, cbMode));
      const el = document.createElement("style");
      el.id = "sh-cb-rgb";
      el.textContent =
        `@keyframes accent-cycle { 0% { --accent: ${s[0]}; } 20% { --accent: ${s[1]}; } ` +
        `40% { --accent: ${s[2]}; } 60% { --accent: ${s[3]}; } 80% { --accent: ${s[4]}; } 100% { --accent: ${s[0]}; } }`;
      document.head.appendChild(el);
    }
  }, [theme, accent, cbMode]);

  // The server is the source of truth for theme/cbmode (the PC leads, remotes
  // follow). User picks send; everything else adopts silently, so two screens
  // converge instead of fighting.
  // The server is authoritative (it persists the house theme): on connect and
  // on every broadcast, adopt. User picks send (below), so last pick wins and
  // every screen converges. Nothing is ever pushed on connect, so a stale
  // screen can never clobber the house on reopen.
  React.useEffect(() => {
    if (!state.connected) return;
    const id = state.theme;
    if (typeof id === "string" && KNOWN_THEMES.has(id) && id !== theme) {
      setTheme(id);
      localStorage.setItem("sh.theme", id);
    }
    if (state.theme === "custom" && typeof state.themeColor === "string" && /^#[0-9a-f]{6}$/i.test(state.themeColor)) {
      const c = state.themeColor.toLowerCase();
      if (c !== accent.toLowerCase()) {
        setAccent(c);
        localStorage.setItem("sh.accent", c);
      }
    }
    const cb = state.cbmode;
    if ((cb === "off" || cb === "protan" || cb === "deutan" || cb === "tritan") && cb !== cbMode) {
      setCbMode(cb);
      localStorage.setItem("sh.cbmode", cb);
    }
  }, [state.connected, state.theme, state.themeColor, state.cbmode]);



  // Custom picker pushes only on real edits (flag), never on connect: an
  // explicit-but-stale custom color must not clobber the house on reopen.
  const customDirty = React.useRef(false);
  React.useEffect(() => {
    if (!state.connected || theme !== "custom" || !customDirty.current) return;
    const t = window.setTimeout(() => {
      customDirty.current = false;
      send({ type: "theme", id: "custom", color: accent, v: 2 });
    }, 250);
    return () => window.clearTimeout(t);
  }, [state.connected, theme, accent]);

  const pickTheme = (t: string) => {
    setTheme(t);
    localStorage.setItem("sh.theme", t);
    if (t === "custom") customDirty.current = true; // color follows via the effect below
    else send({ type: "theme", id: t, v: 2 });
  };

  const pickAccent = (c: string) => {
    customDirty.current = true;
    setAccent(c);
    localStorage.setItem("sh.accent", c);
  };

  React.useEffect(() => {
    const root = document.documentElement;
    if (cbMode === "off") delete root.dataset.cb;
    else root.dataset.cb = cbMode;
  }, [cbMode]);

  const pickCbMode = (m: string) => {
    setCbMode(m);
    localStorage.setItem("sh.cbmode", m);
    send({ type: "cbmode", id: m, v: 2 });
  };

  React.useEffect(() => {
    if (!settingsOpen) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") setSettingsOpen(false);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [settingsOpen]);

  return (
    <div className="app">
      <header className="topbar">
        {isNarrow && (
          <button className="burger" aria-label="switch panel" aria-expanded={menuOn} onClick={() => (menuRender && menuOn ? closeMenu() : openMenu())}>
            <i className="fa-solid fa-bars" aria-hidden="true" />
          </button>
        )}
        <div className="brand" aria-hidden="true" />
        <div className="topmeta">
          <ConnChip label="TW" ok={state.conn?.twitch.ok} detail={state.conn?.twitch.detail} />
          <ConnChip label="TT" ok={state.conn?.tiktok.ok} detail={state.conn?.tiktok.detail} />
        </div>
        {isNarrow && menuRender && (
          <>
            <div className={"mbackdrop" + (menuOn ? " show" : "")} onClick={closeMenu} aria-hidden="true" />
            <div className={"mmenu" + (menuOn ? " show" : "")} role="menu" aria-label="switch panel">
              {M_PANELS.map((p) => (
                <button key={p.id} role="menuitemradio" aria-checked={mPanel === p.id} className={"mitem" + (mPanel === p.id ? " on" : "")} onClick={() => pickMPanel(p.id)}>
                  {p.name}
                </button>
              ))}
              <div className="mdiv" aria-hidden="true" />
              <button
                role="menuitem"
                className="mitem"
                onClick={() => {
                  closeMenu();
                  setSettingsOpen(true);
                  send({ type: "logs" });
                }}
              >
                settings
              </button>
            </div>
          </>
        )}
      </header>

      <main className={"panels" + (isNarrow ? " single" : "")}>
        {(!isNarrow || mPanel === "C") && (
          <section className={"panel chat" + (over === "C" ? " over" : "")} {...dropProps("C")} style={isNarrow ? undefined : { gridColumnStart: pos("C"), order: pos("C") }}>
            <PanelChatM chat={state.chat} activity={state.activity} strip={stripC} send={send} />
          </section>
        )}
        {(!isNarrow || mPanel === "S") && (
          <section className={"panel stats" + (over === "S" ? " over" : "")} {...dropProps("S")} style={isNarrow ? undefined : { gridColumnStart: pos("S"), order: pos("S") }}>
            <PanelStatsM stats={state.stats} twitchViewers={state.twitchViewers} strip={stripS} />
          </section>
        )}
        {(!isNarrow || mPanel === "M") && (
          <section className={"panel music" + (over === "M" ? " over" : "")} {...dropProps("M")} style={isNarrow ? undefined : { gridColumnStart: pos("M"), order: pos("M") }}>
            <PanelMusic music={state.music} pos={state.pos} send={send} appCommand={state.app?.command ?? "!sr"} strip={stripM} results={state.results} searchQ={state.searchQ} trackNotes={state.trackNotes} />
          </section>
        )}
      </main>

      <footer className="statusbar">
        <span className={"led " + (state.connected ? "on" : "")} aria-hidden="true" />
        <span className="status-note">{state.notice || (state.connected ? "connected. music plays in the background app." : "connecting...")}</span>
        <div className="status-right">
          <span className="status-side">
            {state.update?.current ? "v" + state.update.current + " \u00B7 " : ""}
            {IS_REMOTE ? "remote view - changes apply to the main app" : "your settings and notes are saved in the app folder"}
          </span>
          {!isNarrow && (
            <button
              className="gearbtn"
              aria-label="open settings"
              title="settings - themes, account, logs"
              onClick={() => {
                setSettingsOpen(true);
                send({ type: "logs" });
              }}
            >
              <i className="fa-solid fa-gear" aria-hidden="true" />
            </button>
          )}
        </div>
      </footer>

      <Overlay show={!!(state.setup?.required && !wizSkip) && !IS_REMOTE} label="first time setup">
        <SetupWizard
          account={state.account}
          app={state.app}
          send={send}
          onSkip={() => {
            localStorage.setItem("sh.setup.skip", "1");
            setWizSkip(true);
          }}
        />
      </Overlay>

      <Overlay show={settingsOpen} label="settings" onBackdrop={() => setSettingsOpen(false)}>
        <SettingsModal
          account={state.account}
          app={state.app}
          logs={state.logs}
          logError={state.logError}
          send={send}
          theme={theme}
          onTheme={pickTheme}
          accent={accent}
          onAccent={pickAccent}
          cbMode={cbMode}
          onCbMode={pickCbMode}
          update={state.update}
          onClose={() => setSettingsOpen(false)}
        />
      </Overlay>

      {state.whatsNewVersion && !IS_REMOTE && (
        <WhatsNewModal version={state.whatsNewVersion} onClose={() => dismissWhatsNew(state.whatsNewVersion!)} />
      )}
      <Overlay show={state.applying} label="installing update" role="alert">
        <div className="modal">
          <div className="modal-head"><span className="modal-title">installing update</span></div>
          <div className="modal-body"><p className="hint">hang on, the new version is swapping in and the app will restart. music resumes on its own.</p></div>
        </div>
      </Overlay>
    </div>
  );
}

function ConnChip({ label, ok, detail }: { label: string; ok?: boolean; detail?: string }) {
  return (
    <span className="chip" title={detail ?? ""}>
      <span className={"led " + (ok ? "ok" : ok === false ? "down" : "")} aria-hidden="true" />
      {label}
    </span>
  );
}



const PanelChatM = React.memo(function PanelChat({ chat, activity, strip, send }: { chat: { _k?: number }[]; activity: { _k?: number }[]; strip: StripDrag; send: (m: Record<string, unknown>) => void }) {
  const rows = (chat as any[]).slice();
  rows.reverse();
  const [split, setSplit] = React.useState(() => {
    const n = Number(localStorage.getItem("sh.chatsplit") ?? "54");
    return Number.isFinite(n) ? Math.min(85, Math.max(15, n)) : 54;
  });
  const wrapRef = React.useRef<HTMLDivElement>(null);
  const dragSplit = React.useRef<{ y: number; split: number; total: number } | null>(null);
  const onSplitDown = (e: React.PointerEvent<HTMLDivElement>) => {
    const wrap = wrapRef.current;
    if (!wrap) return;
    const cl = wrap.querySelector(".chatlist") as HTMLElement | null;
    const ac = wrap.querySelector(".actcol") as HTMLElement | null;
    if (!cl || !ac) return;
    const total = cl.offsetHeight + ac.offsetHeight;
    if (total <= 0) return;
    dragSplit.current = { y: e.clientY, split, total };
    (e.currentTarget as HTMLElement).setPointerCapture(e.pointerId);
  };
  const onSplitMove = (e: React.PointerEvent<HTMLDivElement>) => {
    const d = dragSplit.current;
    if (!d) return;
    const next = Math.min(85, Math.max(15, d.split + ((e.clientY - d.y) / d.total) * 100));
    setSplit(next);
    localStorage.setItem("sh.chatsplit", String(Math.round(next)));
  };
  const endSplit = () => {
    dragSplit.current = null;
  };
  const [trPop, setTrPop] = React.useState<{ x: number; y: number; text: string } | null>(null);
  const onChatMenu = (e: React.MouseEvent) => {
    const sel = (window.getSelection()?.toString() ?? "").trim();
    if (sel.length === 0) return;
    e.preventDefault();
    setTrPop({ x: e.clientX, y: e.clientY, text: sel.slice(0, 500) });
  };
  return (
    <div className="panel-inner" ref={wrapRef}>
      <div className="strip" {...strip}>
        <span className="grip" aria-hidden="true"><i className="fa-solid fa-grip-vertical" aria-hidden="true" /></span>
        <span className="strip-title">{"chat"}</span>
        <span className="strip-meta">{chat.length} shown</span>
        <ClearChat send={send} />
      </div>
      <div className="chatlist" style={{ flex: `1 1 ${split}%` }} onContextMenu={onChatMenu}>
        {rows.map((e) => (
          <ChatRow key={e._k ?? e.time + e.msg} e={e} />
        ))}
        {rows.length === 0 && <div className="empty">no messages yet</div>}
        {trPop && (
          <TranslatePop
            x={trPop.x}
            y={trPop.y}
            text={trPop.text}
            onClose={() => setTrPop(null)}
          />
        )}
      </div>
      <div className="chatsplit" role="separator" aria-orientation="horizontal" aria-label="resize activity feed" title="drag to resize activity"
        onPointerDown={onSplitDown} onPointerMove={onSplitMove} onPointerUp={endSplit} onPointerCancel={endSplit} />
      <ActivityFeed activity={activity as any[]} send={send} style={{ flex: `1 1 ${100 - split}%` }} />
    </div>
  );
});

function ActivityFeed({ activity, send, style }: { activity: { _k?: number; kind?: string; time: string; text: string; color?: string }[]; send: (m: Record<string, unknown>) => void; style?: React.CSSProperties }) {
  const [showGifts, setShowGifts] = React.useState(() => (localStorage.getItem("sh.gifts") ?? "1") === "1");
  const rows = activity.slice();
  rows.reverse();
  const filtered = showGifts ? rows : rows.filter((r) => r.kind !== "gift");
  return (
    <div className="actcol" style={style}>
      <div className="actbar">
        <span className="strip-title">activity</span>
        <span className="strip-meta">{filtered.length} shown</span>
        <button
          className="mini tgl"
          title="show or hide tiktok gifts in the activity feed"
          aria-pressed={showGifts}
          onClick={() => {
            const next = !showGifts;
            setShowGifts(next);
            localStorage.setItem("sh.gifts", next ? "1" : "0");
          }}
        >
          Activity
        </button>
        <ClearChat send={send} msg="activity-clear" label="Clear" done="Cleared" />
      </div>
      <div className="actlist">
        {filtered.map((e) => (
          <ActivityRow key={e._k ?? e.time + e.text} e={e} />
        ))}
        {filtered.length === 0 && <div className="empty">no activity yet</div>}
      </div>
    </div>
  );
}

const ActivityRow = React.memo(function ({ e }: { e: { time: string; kind?: string; text: string; color?: string } }) {
  return (
    <div className={"arow" + (e.kind === "gift" ? " gift" : "") + (e.kind === "bot" ? " bot" : "")}>
      <span className="ctime">{e.time}</span>
      <span className="amsg" style={e.color ? { color: e.color } : undefined}>{e.text}</span>
    </div>
  );
});

const HOLD_MS = 800;

function ClearChat({ send, msg = "chat-clear", action, label = "Clear", done = "Cleared" }: { send: (m: Record<string, unknown>) => void; msg?: string; action?: string; label?: string; done?: string }) {
  const holding = React.useRef(false);
  const timer = React.useRef<number | undefined>(undefined);
  const [fill, setFill] = React.useState(false);
  const [flash, setFlash] = React.useState(false);

  const start = () => {
    if (holding.current) return;
    holding.current = true;
    setFill(true);
    timer.current = window.setTimeout(() => {
      holding.current = false;
      timer.current = undefined;
      setFill(false);
      send(action ? { type: msg, action } : { type: msg });
      setFlash(true);
      window.setTimeout(() => setFlash(false), 1400);
    }, HOLD_MS);
  };

  const cancel = () => {
    holding.current = false;
    if (timer.current) {
      window.clearTimeout(timer.current);
      timer.current = undefined;
    }
    setFill(false);
  };

  const target = msg === "activity-clear" ? "the activity log on this dashboard" : msg === "logs" ? "the app log" : "the chat on this dashboard";

  return (
    <button
      className={"clear-btn" + (fill ? " holding" : "") + (flash ? " done" : "")}
      title={`hold to clear ${target}`}
      aria-label="clear, hold the button to confirm"
      onPointerDown={start}
      onPointerUp={cancel}
      onPointerLeave={cancel}
      onPointerCancel={cancel}
      onKeyDown={(e) => {
        if ((e.key === "Enter" || e.key === " ") && !e.repeat) start();
      }}
      onKeyUp={cancel}
      onBlur={cancel}
    >
      <span className="clear-label">{flash ? done : label}</span>
      <span className="holdbar" aria-hidden="true" />
    </button>
  );
}

function hexToHsv(hex: string): [number, number, number] {
  const m = /^#?([0-9a-f]{6})$/i.exec(hex.trim());
  if (!m) return [0, 0, 100];
  const n = parseInt(m[1], 16);
  const r = (n >> 16) / 255;
  const g = ((n >> 8) & 0xff) / 255;
  const b = (n & 0xff) / 255;
  const mx = Math.max(r, g, b);
  const mn = Math.min(r, g, b);
  const d = mx - mn;
  let h = 0;
  if (d > 0) {
    if (mx === r) h = ((g - b) / d) % 6;
    else if (mx === g) h = (b - r) / d + 2;
    else h = (r - g) / d + 4;
    h *= 60;
    if (h < 0) h += 360;
  }
  return [h, mx === 0 ? 0 : (d / mx) * 100, mx * 100];
}

function hsvToHex(h: number, s: number, v: number): string {
  s = Math.min(100, Math.max(0, s)) / 100;
  v = Math.min(100, Math.max(0, v)) / 100;
  h = ((h % 360) + 360) % 360;
  const c = v * s;
  const x = c * (1 - Math.abs(((h / 60) % 2) - 1));
  const m = v - c;
  let r = 0;
  let g = 0;
  let b = 0;
  if (h < 60) { r = c; g = x; }
  else if (h < 120) { r = x; g = c; }
  else if (h < 180) { g = c; b = x; }
  else if (h < 240) { g = x; b = c; }
  else if (h < 300) { r = x; b = c; }
  else { r = c; b = x; }
  const to = (q: number) => Math.round((q + m) * 255).toString(16).padStart(2, "0");
  return "#" + to(r) + to(g) + to(b);
}

const PICKER_PRESETS = ["#ffffff", "#ffd60a", "#ff9f1c", "#ff6b35", "#ff5d7a", "#f72585", "#a06bff", "#56a6ff", "#4cc9f0", "#3ddc97", "#80ed99", "#16161a"];

function HexInput({ value, onChange }: { value: string; onChange: (c: string) => void }) {
  const [draft, setDraft] = React.useState(value);
  React.useEffect(() => {
    setDraft(value);
  }, [value]);
  const commit = () => {
    const m = /^#?([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(draft.trim());
    if (!m) {
      setDraft(value);
      return;
    }
    let hex = m[1].toLowerCase();
    if (hex.length === 3) hex = hex.split("").map((c) => c + c).join("");
    onChange("#" + hex);
  };
  return (
    <input
      className="hexinput mono"
      value={draft}
      onChange={(e) => setDraft(e.target.value)}
      onBlur={commit}
      onKeyDown={(e) => {
        if (e.key === "Enter") (e.target as HTMLInputElement).blur();
        if (e.key === "Escape") setDraft(value);
      }}
      spellCheck={false}
      autoComplete="off"
      maxLength={7}
      aria-label="hex color, paste to apply"
    />
  );
}

function CustomPicker({ value, onChange }: { value: string; onChange: (c: string) => void }) {
  const [, s, v] = React.useMemo(() => hexToHsv(value), [value]);
  // Slider hue lives in state (0..360, 360 sticks at the right edge) so the
  // handle never snaps left and gray colors don't yank it around.
  const [hue, setHue] = React.useState(() => hexToHsv(value)[0]);
  React.useEffect(() => {
    const [vh, vs] = hexToHsv(value);
    const mod = ((hue % 360) + 360) % 360;
    if (vs > 0.5 && Math.abs(vh - mod) > 2) setHue(vh);
  }, [value]);
  const hueBase = hsvToHex(hue, 100, 100);
  const set = (nh: number, ns: number, nv: number) => onChange(hsvToHex(nh, ns, nv));

  const padRef = React.useRef<HTMLDivElement>(null);
  const hueRef = React.useRef<HTMLDivElement>(null);

  const padFrom = (clientX: number, clientY: number) => {
    const el = padRef.current;
    if (!el) return;
    const r = el.getBoundingClientRect();
    const ns = Math.min(100, Math.max(0, ((clientX - r.left) / r.width) * 100));
    const nv = Math.min(100, Math.max(0, (1 - (clientY - r.top) / r.height) * 100));
    set(hue, ns, nv);
  };
  const hueFrom = (clientX: number) => {
    const el = hueRef.current;
    if (!el) return;
    const r = el.getBoundingClientRect();
    const nh = Math.min(360, Math.max(0, ((clientX - r.left) / r.width) * 360));
    setHue(nh);
    set(nh, s, v);
  };

  const dragPad = (e: React.PointerEvent<HTMLDivElement>) => {
    e.preventDefault();
    padFrom(e.clientX, e.clientY);
    const move = (ev: PointerEvent) => padFrom(ev.clientX, ev.clientY);
    const up = () => {
      window.removeEventListener("pointermove", move);
      window.removeEventListener("pointerup", up);
      window.removeEventListener("pointercancel", up);
    };
    window.addEventListener("pointermove", move);
    window.addEventListener("pointerup", up);
    window.addEventListener("pointercancel", up);
  };
  const dragHue = (e: React.PointerEvent<HTMLDivElement>) => {
    e.preventDefault();
    hueFrom(e.clientX);
    const move = (ev: PointerEvent) => hueFrom(ev.clientX);
    const up = () => {
      window.removeEventListener("pointermove", move);
      window.removeEventListener("pointerup", up);
      window.removeEventListener("pointercancel", up);
    };
    window.addEventListener("pointermove", move);
    window.addEventListener("pointerup", up);
    window.addEventListener("pointercancel", up);
  };

  return (
    <div className="cpick">
      <div
        className="cpad"
        ref={padRef}
        role="slider"
        aria-label="saturation and brightness"
        aria-valuetext={Math.round(s) + "% saturation, " + Math.round(v) + "% brightness"}
        tabIndex={0}
        style={{ background: "linear-gradient(to top, #000, transparent), linear-gradient(to right, #fff, transparent), " + hueBase }}
        onPointerDown={dragPad}
        onKeyDown={(e) => {
          if (e.key === "ArrowLeft") set(hue, s - 4, v);
          if (e.key === "ArrowRight") set(hue, s + 4, v);
          if (e.key === "ArrowUp") set(hue, s, v + 4);
          if (e.key === "ArrowDown") set(hue, s, v - 4);
        }}
      >
        <span className="cpad-dot" style={{ left: s + "%", top: 100 - v + "%" }} />
      </div>
      <div
        className="chue"
        ref={hueRef}
        role="slider"
        aria-label="hue"
        aria-valuemin={0}
        aria-valuemax={360}
        aria-valuenow={Math.round(hue)}
        tabIndex={0}
        onPointerDown={dragHue}
        onKeyDown={(e) => {
          if (e.key === "ArrowLeft" || e.key === "ArrowRight") {
            const nh = Math.min(360, Math.max(0, hue + (e.key === "ArrowLeft" ? -6 : 6)));
            setHue(nh);
            set(nh, s, v);
          }
        }}
      >
        <span className="chue-dot" style={{ left: (hue / 360) * 100 + "%" }} />
      </div>
      <div className="cpresets">
        {PICKER_PRESETS.map((c) => (
          <button
            key={c}
            className={"cdot" + (c.toLowerCase() === value.toLowerCase() ? " on" : "")}
            style={{ background: c }}
            onClick={() => {
              setHue(hexToHsv(c)[0]);
              onChange(c);
            }}
            aria-label={"pick " + c}
            title={c}
          />
        ))}
      </div>
      <div className="colorrow">
        <span className="cprev" style={{ background: value }} aria-hidden="true" />
        <HexInput value={value} onChange={onChange} />
      </div>
    </div>
  );
}

function TranslatePop({ x, y, text, onClose }: { x: number; y: number; text: string; onClose: () => void }) {
  const [phase, setPhase] = React.useState<"ask" | "loading" | "done" | "error">("ask");
  const [out, setOut] = React.useState("");
  const [src, setSrc] = React.useState("");
  const ref = React.useRef<HTMLDivElement>(null);

  React.useEffect(() => {
    const down = (e: PointerEvent) => {
      if (ref.current && !ref.current.contains(e.target as Node)) onClose();
    };
    const key = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("pointerdown", down);
    window.addEventListener("keydown", key);
    return () => {
      window.removeEventListener("pointerdown", down);
      window.removeEventListener("keydown", key);
    };
  }, [onClose]);

  const run = () => {
    setPhase("loading");
    fetch("/api/translate?q=" + encodeURIComponent(text))
      .then(async (r) => {
        if (!r.ok) throw new Error("bad");
        const j = await r.json();
        setOut((j.text as string) ?? "");
        setSrc((j.source as string) ?? "");
        setPhase("done");
      })
      .catch(() => setPhase("error"));
  };

  return (
    <div
      ref={ref}
      className="trpop"
      style={{ left: Math.max(8, Math.min(x, window.innerWidth - 330)), top: Math.max(8, Math.min(y, window.innerHeight - 150)) }}
    >
      <div className="trorig">{text.length > 120 ? text.slice(0, 120) + "..." : text}</div>
      {phase === "ask" && (
        <button className="mini primary" onClick={run}>translate to english</button>
      )}
      {phase === "loading" && <span className="trsrc">translating...</span>}
      {phase === "error" && <span className="trsrc">translation failed</span>}
      {phase === "done" && (
        <>
          <div className="trtext">{out}</div>
          <div className="trsrc">{!src ? "translated" : src === "en" ? "already english" : "from " + src}</div>
        </>
      )}
    </div>
  );
}

function escRx(s: string): string {
  return (s ?? "").replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

const TRUSTED_IMG_HOST = /\.tiktokcdn(-us)?\.com$/i;

function isTrustedImg(url: string): boolean {
  try {
    return TRUSTED_IMG_HOST.test(new URL(url).hostname);
  } catch {
    return false;
  }
}

function stickerImg(src: string, key: string | number, big?: boolean) {
  return (
    <img
      key={key}
      className={big ? "sticker big" : "sticker"}
      src={src}
      alt=""
      loading="lazy"
      referrerPolicy="no-referrer"
      onError={(ev) => { (ev.currentTarget as HTMLImageElement).style.display = "none"; }}
    />
  );
}

function MsgBody({ msg, emotes }: { msg: string; emotes?: { id: string; uuid: string; img: string }[] }) {
  const text = String(msg ?? "");
  // A pasted <img> tag with a trusted src renders as just the sticker.
  const fullTag = /^\s*<img\b[^>]*\bsrc=["']([^"']+)["'][^>]*>\s*$/i.exec(text);
  if (fullTag && isTrustedImg(fullTag[1])) {
    return <span className="msg">{stickerImg(fullTag[1], "full", true)}</span>;
  }
  const list = (emotes ?? []).filter((m) => m.img);
  const byToken = new Map<string, { img: string; id: string }>();
  const alts: string[] = [];
  for (const m of list) {
    for (const tok of ["[" + m.id + "]", "[" + m.uuid + "]", ":" + m.id + ":"]) {
      if (!tok || tok === "[]" || tok === "::") continue;
      if (!byToken.has(tok)) {
        byToken.set(tok, m);
        alts.push(escRx(tok));
      }
    }
  }
  const used = new Set<string>();
  let chunks: string[] = [text];
  if (alts.length > 0) {
    const rx = new RegExp("(" + alts.join("|") + ")", "g");
    chunks = text.split(rx);
  }
  const parts: React.ReactNode[] = [];
  let k = 0;
  const pushTextWithUrls = (chunk: string) => {
    const urlRx = /(https?:\/\/[^\s"'<>]*\.tiktokcdn(?:-us)?\.com\/[^\s"'<>]*)/gi;
    let last = 0;
    let m: RegExpExecArray | null;
    let hitUrl = false;
    while ((m = urlRx.exec(chunk)) !== null) {
      const url = m[1].replace(/[.,!?;)]+$/, "");
      if (!isTrustedImg(url)) continue;
      hitUrl = true;
      if (m.index > last) parts.push(<React.Fragment key={k++}>{chunk.slice(last, m.index)}</React.Fragment>);
      parts.push(stickerImg(url, k++));
      last = m.index + url.length;
    }
    if (last > 0) {
      if (last < chunk.length) parts.push(<React.Fragment key={k++}>{chunk.slice(last)}</React.Fragment>);
    } else {
      parts.push(<React.Fragment key={k++}>{chunk}</React.Fragment>);
    }
    return hitUrl;
  };
  for (const chunk of chunks) {
    const hit = byToken.get(chunk);
    if (!hit) {
      pushTextWithUrls(chunk);
      continue;
    }
    used.add(hit.img);
    parts.push(stickerImg(hit.img, k++));
  }
  const rest = list.filter((m) => !used.has(m.img));
  return (
    <span className="msg">
      {parts}
      {rest.map((m, i) => stickerImg(m.img, "r" + i))}
    </span>
  );
}

function ChatRow({ e }: { e: any }) {
  const tag = e.role === "bot" ? "BOT" : e.tag;
  const [imgSrc, setImgSrc] = React.useState(e.avatar || e.avatarFb || "");
  React.useEffect(() => { setImgSrc(e.avatar || e.avatarFb || ""); }, [e.avatar, e.avatarFb]);
  const who = (
    <>
      {imgSrc ? (
        <img
          className="chatpfp"
          src={imgSrc}
          alt=""
          loading="lazy"
          referrerPolicy="no-referrer"
          onError={() => setImgSrc((cur: string) => (e.avatarFb && cur !== e.avatarFb ? e.avatarFb : ""))}
        />
      ) : (
        <span className="chatpfp fallback" style={{ background: e.color || undefined }} title={e.user}>
          {(e.user || "?").charAt(0).toUpperCase()}
        </span>
      )}
      <span className="user" style={{ color: e.color }}>
        {(e.isMod || e.isBroad) && <i className="fa-solid fa-shield-halved modmark" aria-hidden="true" />}
            {e.fanclubBadge ? <img className="fanbadge" src={e.fanclubBadge} alt="" referrerPolicy="no-referrer" title={e.fanclubName ? e.fanclubName + (e.fanclubLevel > 0 ? " lv" + e.fanclubLevel : "") : "fanclub"} onError={(ev) => { (ev.currentTarget as HTMLImageElement).style.display = "none"; }} /> : null}
        {e.user}
      </span>
    </>
  );
  return (
    <div className={"crow " + (e.role === "bot" ? "bot" : "")}>
      <span className="ctime">{e.time}</span>
      {e.role === "bot" ? (
        <>
          <span className="tag bot">{tag}</span>
          <span className="msg" style={e.color ? { color: e.color } : undefined}>{e.msg}</span>
        </>
      ) : (
        <>
          <img
            className={"taglogo " + (e.tag === "TW" ? "tw" : "tt")}
            src={e.tag === "TW" ? "./platform-twitch.png" : "./platform-tiktok.png"}
            alt={e.tag === "TW" ? "Twitch" : "TikTok"}
            title={e.tag === "TW" ? "Twitch" : "TikTok"}
            loading="lazy"
          />
          {e.profileUrl ? (
            <a className="who" href={e.profileUrl} target="_blank" rel="noreferrer" title={"open " + e.user + " profile"}>
              {who}
            </a>
          ) : who}
          <MsgBody msg={e.msg} emotes={e.emotes} />
        </>
      )}
    </div>
  );
}

function Srow({ label, value, wide }: { label: string; value: string; wide?: boolean }) {
  return (
    <div className={"srow" + (wide ? " wide" : "")}>
      <span className="stat-label">{label}</span>
      <span className="sval mono">{value}</span>
    </div>
  );
}

const PanelStatsM = React.memo(function PanelStats({ stats, twitchViewers, strip }: { stats: any; twitchViewers: number; strip: StripDrag }) {
  return (
    <div className="panel-inner">
      <div className="strip" {...strip}>
        <span className="grip" aria-hidden="true"><i className="fa-solid fa-grip-vertical" aria-hidden="true" /></span>
        <span className="strip-title">{"stats"}</span>
        <span className="strip-meta">{stats ? fmt(stats.total) + " messages" : ""}</span>
      </div>
      <div className="statgrid">
        <div className="statgroup">audience</div>
        <Srow label="live viewers" value={stats ? fmt(stats.viewers) : "-"} />
        <Srow label="peak viewers" value={stats ? fmt(stats.peakViewers) : "-"} />
        <Srow label="twitch viewers" value={twitchViewers < 0 ? "off" : fmt(twitchViewers)} />
        <Srow label="follows" value={stats ? fmt(stats.follows) : "-"} />
        <Srow label="joins" value={stats ? fmt(stats.joins) : "-"} wide />
        <div className="statgroup">engagement</div>
        <Srow label="total likes" value={stats ? fmt(stats.totalLikes) : "-"} />
        <Srow label="msg / min" value={stats ? fmt(stats.tiktokPerMin + stats.twitchPerMin) : "-"} />
        <Srow label="shares" value={stats ? fmt(stats.shares) : "-"} wide />
        <div className="statgroup">gifts</div>
        <Srow label="gifts" value={stats ? fmt(stats.gifts) : "-"} />
        <Srow label="gift value" value={stats ? fmt(stats.giftValue) : "-"} />
      </div>
    </div>
  );
});

function PanelMusic({ music, pos, send, appCommand, strip, results, searchQ, trackNotes }: { music: Music | null; pos: { position: number; playing: boolean }; send: (m: Record<string, unknown>) => void; appCommand: string; strip: StripDrag; results: TrackResultShape[]; searchQ: string; trackNotes: Record<string, TrackNote> }) {
  const [eqOpen, setEqOpen] = React.useState(false);
  const [historyOpen, setHistoryOpen] = React.useState(false);
  const [likedOpen, setLikedOpen] = React.useState(false);
  const [blockedOpen, setBlockedOpen] = React.useState(false);
  return (
    <div className="panel-inner">
      <div className="strip" {...strip}>
        <span className="grip" aria-hidden="true"><i className="fa-solid fa-grip-vertical" aria-hidden="true" /></span>
        <span className="strip-title">{"music"}</span>
        <span className="strip-meta">{music ? music.queue.length + " queued" : ""}</span>
        <span className="strip-div" aria-hidden="true" />
        <IconBtn title="recently played songs" label="recently played songs" pressed={historyOpen} className="nav" onClick={() => setHistoryOpen((v) => !v)}>
          <i className="fa-solid fa-clock-rotate-left" aria-hidden="true" />
        </IconBtn>
        <IconBtn title="songs you liked" label="songs you liked" pressed={likedOpen} className="nav" onClick={() => setLikedOpen((v) => !v)}>
          <i className="fa-solid fa-heart" aria-hidden="true" />
        </IconBtn>
        <IconBtn title="blocked songs - they will never play again" label="blocked songs" pressed={blockedOpen} className="nav" onClick={() => setBlockedOpen((v) => !v)}>
          <i className="fa-solid fa-ban" aria-hidden="true" />
        </IconBtn>
        <IconBtn title="equalizer" label="equalizer" pressed={eqOpen} className="nav" onClick={() => setEqOpen((v) => !v)}>
          <i className="fa-solid fa-sliders" aria-hidden="true" />
        </IconBtn>
      </div>
      <div className="music-modes">
        <button
          className="mini tgl"
          title="when the queue runs out, keep playing similar songs"
          aria-pressed={!!music?.radio}
          onClick={() => send({ type: "radio", on: !music?.radio })}
        >
          Radio
        </button>
        <button
          className="mini tgl"
          title={"fade the end of each song out and the next one in" + (music?.crossfade ? " - currently " + (music?.crossfadeSeconds ?? 4) + "s overlap" : "")}
          aria-pressed={!!music?.crossfade}
          onClick={() => send({ type: "crossfade", on: !music?.crossfade })}
        >
          {music?.crossfade ? "Xfade · " + (music?.crossfadeSeconds ?? 4) + "s" : "Xfade"}
        </button>
        <button
          className="mini tgl"
          title="let viewers request songs from chat (saved, stays as set after restart)"
          aria-pressed={music?.requests ?? true}
          onClick={() => send({ type: "requests", on: !(music?.requests ?? true) })}
        >
          Requests
        </button>
      </div>
      <NowPlaying music={music} pos={pos} send={send} />
      {historyOpen && <HistoryListM history={music?.history ?? []} send={send} onClose={() => setHistoryOpen(false)} />}
      {likedOpen && <LikedListM liked={music?.liked ?? []} send={send} onClose={() => setLikedOpen(false)} />}
      {blockedOpen && <BlockedListM blocked={music?.blocked ?? []} send={send} onClose={() => setBlockedOpen(false)} />}
      {eqOpen && <EqRowM music={music} send={send} onClose={() => setEqOpen(false)} />}
      <div className="section-label">find a track</div>
      <SearchBoxM send={send} results={results} searchQ={searchQ} notes={trackNotes} />
      <div className="section-label">up next</div>
      <QueueListM music={music} send={send} />
    </div>
  );
}

function NowPlaying({ music, pos, send }: { music: Music | null; pos: { position: number; playing: boolean }; send: (m: Record<string, unknown>) => void }) {
  const [cur, setCur] = React.useState((music?.now && pos.playing) ? pos.position : 0);
  const [vol, setVol] = React.useState(music?.volume ?? 25);
  const [seekHover, setSeekHover] = React.useState({ left: 0, top: 0, sec: 0, on: false });
  const base = React.useRef({ pos: 0, at: 0 });
  const playingRef = React.useRef(false);
  const volTimer = React.useRef<number | undefined>(undefined);
  const dragCur = React.useRef(0);
  const scrubbing = React.useRef(false);
  const prevIdRef = React.useRef<string | null>(null);

  const serverPos = pos.position;
  const playing = pos.playing;
  playingRef.current = playing;
  const nowRef = React.useRef<string | null>(null);
  nowRef.current = music?.now?.id ?? null;

  // Playback shortcuts, ignored while typing in a text field:
  //   Space  toggle play/pause
  //   E      go back to the previous song
  //   T      skip to the next song
  React.useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.repeat || e.ctrlKey || e.altKey || e.metaKey) return;
      const el = document.activeElement as HTMLElement | null;
      const tag = el?.tagName;
      if (tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT") return;
      if (el?.isContentEditable) return;

      const key = e.key.toLowerCase();
      if (key === "e") {
        if (!nowRef.current) return;
        send({ type: "prev" });
        e.preventDefault();
        return;
      }
      if (key === "t") {
        if (!nowRef.current) return;
        send({ type: "skip" });
        e.preventDefault();
        return;
      }
      if (key !== " ") return;
      // A focused button would otherwise be activated a second time by Space.
      if (tag === "BUTTON" || tag === "A" || el?.getAttribute("role") === "button" || el?.getAttribute("role") === "slider") return;
      e.preventDefault();
      send({ type: "pause", paused: playingRef.current });
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [send]);

  useEffect(() => {
    if (music && typeof music.volume === "number" && music.volume !== vol) setVol(music.volume);
  }, [music?.volume]);

  useEffect(() => {
    const id = music?.now?.id ?? null;
    if (prevIdRef.current !== id) {
      prevIdRef.current = id;
      base.current = { pos: 0, at: Date.now() };
      setCur(0);
    }
  }, [music?.now?.id]);

  useEffect(() => {
    base.current = { pos: serverPos, at: Date.now() };
    if (!scrubbing.current) setCur(serverPos);
  }, [serverPos]);

  useEffect(() => {
    const t = window.setInterval(() => {
      if (playingRef.current && !scrubbing.current) setCur(base.current.pos + (Date.now() - base.current.at) / 1000);
    }, 250);
    return () => window.clearInterval(t);
  }, []);

  const commitVol = (v: number) => {
    setVol(v);
    if (volTimer.current) window.clearTimeout(volTimer.current);
    volTimer.current = window.setTimeout(() => send({ type: "volume", value: v }), 250);
  };

  const now = music?.now ?? null;
  const dur = now?.duration ?? 0;
  const pct = dur > 0 ? Math.min(100, Math.max(0, (cur / dur) * 100)) : 0;
  const stateText = now ? (playing ? "PLAYING" : "PAUSED") : "STOPPED";
  const liked = !!now && (music?.liked?.some((l) => l.id === now.id) ?? false);

  const likeCurrent = () => {
    if (!now) return;
    send({ type: "like", id: now.id, title: now.title, channel: now.channel, duration: now.duration });
  };

  const scrub = (clientX: number, el: HTMLDivElement) => {
    if (dur <= 0) return;
    const r = el.getBoundingClientRect();
    const frac = Math.min(1, Math.max(0, (clientX - r.left) / r.width));
    dragCur.current = frac * dur;
    setCur(dragCur.current);
  };

  const onSeekDown = (e: React.PointerEvent<HTMLDivElement>) => {
    const el = e.currentTarget;
    el.setPointerCapture(e.pointerId);
    scrubbing.current = true;
    scrub(e.clientX, el);
    onSeekHover(e);
    const onMove = (ev: PointerEvent) => {
      scrub(ev.clientX, el);
      const r = el.getBoundingClientRect();
      const frac = Math.min(1, Math.max(0, (ev.clientX - r.left) / r.width));
      setSeekHover({ left: r.left + frac * r.width, top: r.top, sec: frac * dur, on: true });
    };
    const onUp = () => {
      scrubbing.current = false;
      el.removeEventListener("pointermove", onMove);
      el.removeEventListener("pointerup", onUp);
      el.removeEventListener("pointercancel", onUp);
      setSeekHover((h) => ({ ...h, on: false }));
      send({ type: "seek", position: dragCur.current });
    };
    el.addEventListener("pointermove", onMove);
    el.addEventListener("pointerup", onUp);
    el.addEventListener("pointercancel", onUp);
  };

  const seekBy = (delta: number) => send({ type: "seek", position: Math.max(0, cur + delta) });

  const onSeekHover = (e: React.PointerEvent<HTMLDivElement>) => {
    if (!now) return;
    const r = e.currentTarget.getBoundingClientRect();
    const frac = Math.min(1, Math.max(0, (e.clientX - r.left) / r.width));
    setSeekHover({ left: r.left + frac * r.width, top: r.top, sec: frac * dur, on: true });
  };

  return (
    <div className={"now" + (now ? "" : " is-empty")}>
      <TrackThumb id={now?.id ?? ""} className="art" alt="cover art" />
      <div className="now-main">
        <div className="now-head">
          <span className={"state " + (now ? (playing ? "playing" : "paused") : "")}>{stateText}</span>
          <span className="now-by">{now ? "by " + now.by : "nothing playing"}</span>
        </div>
        <div className="now-title" title={now?.title ?? ""}>{now?.title ?? "queue is empty"}</div>
        {!now && <div className="now-hint">search below to start a track</div>}
        {now && now.channel && <div className="now-artist" title={now.channel}>{now.channel}</div>}
        {now && <div className="now-meta mono">{fmtClock(cur)} / {fmtClock(dur)}</div>}
        <div
          className="progress"
          role="slider"
          aria-label="seek"
          aria-valuemin={0}
          aria-valuemax={Math.round(dur)}
          aria-valuenow={Math.round(cur)}
          tabIndex={0}
          onPointerDown={onSeekDown}
          onPointerMove={onSeekHover}
          onPointerLeave={() => setSeekHover((h) => ({ ...h, on: false }))}
          onKeyDown={(e) => {
            if (e.key === "ArrowLeft") seekBy(-5);
            if (e.key === "ArrowRight") seekBy(5);
          }}
        >
          {now && (
            <div className={"seek-tip" + (seekHover.on ? " show" : "")} style={{ left: seekHover.left, top: seekHover.top - 10 }} aria-hidden="true">
              {fmtClock(seekHover.sec)}
            </div>
          )}
          <div className="progress-fill" style={{ width: pct + "%" }} />
          {now && <div className="progress-handle" style={{ left: pct + "%" }} />}
        </div>
        <div className="transport">
          <IconBtn title="previous song - E" onClick={() => send({ type: "prev" })}><i className="fa-solid fa-backward-step" aria-hidden="true" /></IconBtn>
          <button className="play" onClick={() => send({ type: "pause", paused: playingRef.current })} aria-label="toggle play pause" title="play/pause - Space">
            {now && !playing ? <i className="fa-solid fa-play" aria-hidden="true" /> : <i className="fa-solid fa-pause" aria-hidden="true" />}
          </button>
          <IconBtn title="skip to next - T" onClick={() => send({ type: "skip" })}><i className="fa-solid fa-forward-step" aria-hidden="true" /></IconBtn>
          {now && (
            <IconBtn title="replay this song from the start" onClick={() => send({ type: "replay" })}><i className="fa-solid fa-rotate-right" aria-hidden="true" /></IconBtn>
          )}
          {now && (
            <IconBtn title={music?.loop ? "loop off - let songs advance" : "loop on - replay this song until turned off"} label="loop this song" pressed={!!music?.loop} className="loop" onClick={() => send({ type: "loop", on: !music?.loop })}><i className="fa-solid fa-repeat" aria-hidden="true" /></IconBtn>
          )}
          {now && (
            <IconBtn className={"like" + (liked ? " liked" : "")} title={liked ? "undo like" : "like this song"} onClick={likeCurrent}>
              <i className={liked ? "fa-solid fa-heart" : "fa-regular fa-heart"} aria-hidden="true" />
            </IconBtn>
          )}
          {now && (
            <IconBtn className="block" title="block this song - it will never play again" onClick={() => send({ type: "block", id: now.id, title: now.title, channel: now.channel, duration: now.duration })}>
              <i className="fa-solid fa-ban" aria-hidden="true" />
            </IconBtn>
          )}
        </div>
        <div className="volrow">
          <span className="vol-label">vol</span>
          <input
            className="slider"
            type="range"
            min={0}
            max={100}
            value={vol}
            onChange={(e) => commitVol(Number(e.target.value))}
            aria-label="volume"
          />
          <span className="vol-num mono">{vol}</span>
        </div>
      </div>
    </div>
  );
}

const EQ_LABELS = ["31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];
const DEFAULT_BANDS = Array(10).fill(0) as number[];
const EQ_PRESETS: { name: string; bands: number[] }[] = [
  { name: "Flat", bands: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0] },
  { name: "Bass+", bands: [7, 6, 4, 1, 0, 0, 0, 0, 1, 0] },
  { name: "Vocal", bands: [-2, -1, 0, 1, 2, 3, 3, 2, 1, -1] },
  { name: "Club", bands: [6, 5, 2, 0, -1, 0, 1, 2, 4, 4] },
];

const EqRowM = React.memo(function EqRow({ music, send, onClose }: { music: Music | null; send: (m: Record<string, unknown>) => void; onClose: () => void }) {
  const [bands, setBands] = React.useState<number[]>(music?.eq?.length === 10 ? music.eq : DEFAULT_BANDS);
  const [loud, setLoud] = React.useState(music?.loudness ?? false);
  const timer = React.useRef<number | undefined>(undefined);

  useEffect(() => {
    if (music && Array.isArray(music.eq) && music.eq.length === 10) setBands(music.eq);
    if (music && typeof music.loudness === "boolean") setLoud(music.loudness);
  }, [music?.eq, music?.loudness]);

  const queue = (msg: Record<string, unknown>) => {
    if (timer.current) window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => send(msg), 250);
  };

  const setBand = (i: number, v: number) => {
    const next = bands.slice();
    next[i] = v;
    setBands(next);
    queue({ type: "eq", bands: next });
  };

  const applyPreset = (p: number[]) => {
    const next = p.slice();
    setBands(next);
    queue({ type: "eq", bands: next });
  };

  const toggleLoud = () => {
    const next = !loud;
    setLoud(next);
    queue({ type: "loudness", on: next });
  };

  const reset = () => applyPreset(EQ_PRESETS[0].bands);

  const activePreset = (p: number[]) => p.every((v, i) => v === bands[i]);

  return (
    <div>
      <ListHead icon="fa-solid fa-sliders" title="equalizer" count={10} onClose={onClose} />
      <div className="eq">
      <div className="eqpresets">
        {EQ_PRESETS.map((p) => (
          <button key={p.name} className={"mini" + (activePreset(p.bands) ? " eqon" : "")} onClick={() => applyPreset(p.bands)}>
            {p.name}
          </button>
        ))}
        <button className="mini" onClick={reset}>Reset</button>
      </div>
      <div className="eqpanel">
        <div className="eqrack">
          {EQ_LABELS.map((lab, i) => (
            <EqBand key={lab} label={lab} value={bands[i]} onChange={(v) => setBand(i, v)} />
          ))}
        </div>
      </div>
      <div className="eqfoot">
        <span className="eqhint">changes apply live and save automatically</span>
        <button
          className="mini tgl"
          title="auto-level every song (loudness normalization)"
          aria-pressed={loud}
          onClick={toggleLoud}
        >
          Auto
        </button>
      </div>
      </div>
    </div>
  );
});

function EqBand({ label, value, onChange }: { label: string; value: number; onChange: (v: number) => void }) {
  const ref = React.useRef<HTMLDivElement>(null);
  const v = Math.max(-12, Math.min(12, value));
  const pct = ((v + 12) / 24) * 100;

  const setFromY = (clientY: number) => {
    const el = ref.current;
    if (!el) return;
    const r = el.getBoundingClientRect();
    const frac = 1 - (clientY - r.top) / r.height;
    const next = Math.round((Math.max(0, Math.min(1, frac)) * 24 - 12) * 2) / 2;
    onChange(next);
  };

  return (
    <div className="eqband">
      <span className={"eqval mono" + (v !== 0 ? " on" : "")}>{v > 0 ? "+" : ""}{v.toFixed(1)}</span>
      <div
        className="eq-track"
        ref={ref}
        role="slider"
        aria-label={"eq " + label}
        aria-valuemin={-12}
        aria-valuemax={12}
        aria-valuenow={v}
        tabIndex={0}
        onPointerDown={(e) => {
          e.preventDefault();
          (e.currentTarget as HTMLElement).setPointerCapture(e.pointerId);
          setFromY(e.clientY);
          const onMove = (ev: PointerEvent) => setFromY(ev.clientY);
          const onUp = () => {
            window.removeEventListener("pointermove", onMove);
            window.removeEventListener("pointerup", onUp);
            window.removeEventListener("pointercancel", onUp);
          };
          window.addEventListener("pointermove", onMove);
          window.addEventListener("pointerup", onUp);
          window.addEventListener("pointercancel", onUp);
        }}
        onKeyDown={(e) => {
          if (e.key === "ArrowUp" || e.key === "ArrowRight") onChange(Math.min(12, v + 0.5));
          if (e.key === "ArrowDown" || e.key === "ArrowLeft") onChange(Math.max(-12, v - 0.5));
        }}
      >
        <span className="eq-fill" style={{ height: pct + "%" }} />
        <span className="eq-handle" style={{ top: 100 - pct + "%" }} />
      </div>
      <span className="eqfreq">{label}</span>
    </div>
  );
}

function TrackThumb({ id, className, alt }: { id: string; className?: string; alt?: string }) {
  const [ok, setOk] = React.useState(true);
  useEffect(() => {
    setOk(true);
  }, [id]);
  const cls = "thumb " + (className ?? "");
  return (
    <span className={cls}>
      <span className="noart thumb-ph" aria-hidden="true"><i className="fa-solid fa-music" aria-hidden="true" /></span>
      {id && ok && (
        <img className="thumb-img" src={"/api/thumb/" + encodeURIComponent(id)} alt={alt ?? ""} loading="lazy" decoding="async" onError={() => setOk(false)} />
      )}
    </span>
  );
}

const QueueListM = React.memo(function QueueList({ music, send }: { music: Music | null; send: (m: Record<string, unknown>) => void }) {
  const q = music?.queue ?? [];
  const fromRef = React.useRef<number | null>(null);
  const overRef = React.useRef<number | null>(null);
  const rowRefs = React.useRef<(HTMLDivElement | null)[]>([]);

  const markOver = (i: number | null) => {
    const prev = overRef.current;
    if (prev === i) return;
    if (prev !== null) rowRefs.current[prev]?.classList.remove("dropto");
    if (i !== null) rowRefs.current[i]?.classList.add("dropto");
    overRef.current = i;
  };
  const finish = () => {
    dragKind = null;
    fromRef.current = null;
    markOver(null);
  };

  return (
    <div className="queuelist" onDragOver={(e) => e.preventDefault()} onDrop={(e) => {
      e.preventDefault();
      const f = fromRef.current ?? Number(e.dataTransfer.getData("text/plain"));
      const to = overRef.current;
      if (Number.isFinite(f) && to !== null && f !== to) send({ type: "move", from: f, to });
      finish();
    }}>
      {q.length > 0 && (
        <div className="qactions">
          <button className="mini" onClick={() => send({ type: "clearqueue" })}>clear queue</button>
        </div>
      )}
      {q.map((t, i) => (
        <div className="qrow" key={t.id + i}
          ref={(el) => { rowRefs.current[i] = el; }}
          draggable
          onDragStart={(e) => { dragKind = "queue"; fromRef.current = i; e.dataTransfer.setData("text/plain", String(i)); e.dataTransfer.effectAllowed = "move"; }}
          onDragOver={(e) => { if (dragKind && dragKind !== "queue") return; e.preventDefault(); e.dataTransfer.dropEffect = "move"; markOver(i); }}
          onDragEnd={finish}>
          <TrackThumb id={t.id} className="qart" alt="" />
          <span className="qidx mono">{i + 1}</span>
          <span className="qtitle" title={t.title}>{t.title}</span>
          <span className="qby">{t.by}</span>
          <span className="qdur mono">{t.durationLabel}</span>
          <button className="qgo" onClick={() => send({ type: "playat", index: i })} aria-label="play now" title="play now - interrupts the current track"><i className="fa-solid fa-play" aria-hidden="true" /></button>
          <button className="qx" onClick={() => send({ type: "remove", index: i })} aria-label="remove from queue" title="remove from queue"><i className="fa-solid fa-xmark" aria-hidden="true" /></button>
        </div>
      ))}
      {q.length === 0 && <div className="empty">queue is empty, request songs in chat</div>}
    </div>
  );
});

function playTrack(send: (m: Record<string, unknown>) => void, t: Track) {
  send({ type: "play", id: t.id, title: t.title, channel: t.channel, duration: t.duration });
}

function ListHead({ icon, title, count, onClose }: { icon: string; title: string; count: number; onClose: () => void }) {
  return (
    <div className="listhead">
      <i className={icon} aria-hidden="true" />
      <span className="strip-title">{title}</span>
      <span className="strip-meta">{count}</span>
      <button className="qx" onClick={onClose} aria-label={"close " + title} title="close"><i className="fa-solid fa-xmark" aria-hidden="true" /></button>
    </div>
  );
}

const HistoryListM = React.memo(function HistoryList({ history, send, onClose }: { history: Track[]; send: (m: Record<string, unknown>) => void; onClose: () => void }) {
  return (
    <div>
      <ListHead icon="fa-solid fa-clock-rotate-left" title="history" count={history.length} onClose={onClose} />
      <div className="queuelist liblist">
      {history.map((t) => (
        <div className="qrow" key={t.id}>
          <TrackThumb id={t.id} className="qart" alt="" />
          <span className="qtitle" title={t.title}>{t.title}</span>
          <span className="qby">{t.by}</span>
          <span className="qdur mono">{t.durationLabel}</span>
          <button className="mini" onClick={() => playTrack(send, t)} aria-label="play from history">{"play"}</button>
        </div>
      ))}
      {history.length === 0 && <div className="empty">no songs played yet</div>}
      </div>
    </div>
  );
});

// Unliking is undoable for a minute. The server toggle is immediate and
// saved, so the undo window is purely local: removed songs stay in the list
// marked as going away, with a live countdown, an undo button and an x to
// drop them now. They disappear on their own when the timer runs out.
const UNDO_LINGER_MS = 60000;

type Removed = { t: Track; until: number };

const LikedListM = React.memo(function LikedList({ liked, send, onClose }: { liked: Track[]; send: (m: Record<string, unknown>) => void; onClose: () => void }) {
  const [removed, setRemoved] = React.useState<Removed[]>([]);
  const [tick, setTick] = React.useState(0);

  // One interval for the whole list. Re-arms whenever the set changes so a
  // song unliked right after a sweep still gets its own full minute.
  React.useEffect(() => {
    if (removed.length === 0) return;
    const t = window.setInterval(() => {
      setTick((n) => n + 1);
      setRemoved((cur) => {
        const now = Date.now();
        const kept = cur.filter((r) => r.until > now);
        return kept.length === cur.length ? cur : kept;
      });
    }, 1000);
    return () => window.clearInterval(t);
  }, [removed.length]);

  const unlike = (t: Track) => {
    send({ type: "like", id: t.id, title: t.title, channel: t.channel, duration: t.duration });
    setRemoved((cur) => [
      ...cur.filter((r) => r.t.id !== t.id),
      { t, until: Date.now() + UNDO_LINGER_MS },
    ]);
  };

  // Undo is a second toggle, so it only works while the row is still here.
  const undo = (t: Track) => {
    send({ type: "like", id: t.id, title: t.title, channel: t.channel, duration: t.duration });
    setRemoved((cur) => cur.filter((r) => r.t.id !== t.id));
  };

  const drop = (id: string) => setRemoved((cur) => cur.filter((r) => r.t.id !== id));

  // A song can come back on its own (undo from the heart button, or another
  // client re-liking it), so drop any lingering row for a track that is
  // liked again instead of showing it twice.
  const lingering = removed.filter((r) => !liked.some((l) => l.id === r.t.id));

  return (
    <div>
      <ListHead icon="fa-solid fa-heart" title="liked" count={liked.length} onClose={onClose} />
      <div className="queuelist liblist">
      {liked.map((t) => (
        <div className="qrow" key={t.id}>
          <TrackThumb id={t.id} className="qart" alt="" />
          <span className="qtitle" title={t.title}>{t.title}</span>
          <span className="qby">{t.by}</span>
          <span className="qdur mono">{t.durationLabel}</span>
          <button className="mini" onClick={() => playTrack(send, t)} aria-label="play liked song">{"play"}</button>
          <button className="mini" onClick={() => send({ type: "queue", id: t.id, title: t.title, channel: t.channel, duration: t.duration })} aria-label="queue liked song">{"queue"}</button>
          <button className="mini" onClick={() => unlike(t)} aria-label="remove from liked">{"unlike"}</button>
        </div>
      ))}
      {lingering.map((r) => {
        const left = Math.max(0, Math.ceil((r.until - Date.now()) / 1000));
        return (
          <div className="qrow undo" key={"undo-" + r.t.id}>
            <TrackThumb id={r.t.id} className="qart" alt="" />
            <span className="qtitle" title={r.t.title}>{r.t.title}</span>
            <span className="qby">{"unliked, " + left + "s to undo"}</span>
            <span className="qdur mono">{r.t.durationLabel}</span>
            <button className="mini primary" onClick={() => undo(r.t)} aria-label="undo unlike">{"undo"}</button>
            <button className="qx" onClick={() => drop(r.t.id)} aria-label="remove now" title="remove it now, no undo"><i className="fa-solid fa-xmark" aria-hidden="true" /></button>
          </div>
        );
      })}
      {liked.length === 0 && lingering.length === 0 && <div className="empty">no liked songs yet</div>}
      </div>
    </div>
  );
});

const BlockedListM = React.memo(function BlockedList({ blocked, send, onClose }: { blocked: Track[]; send: (m: Record<string, unknown>) => void; onClose: () => void }) {
  return (
    <div>
      <ListHead icon="fa-solid fa-ban" title="blocked" count={blocked.length} onClose={onClose} />
      <div className="queuelist liblist">
      {blocked.map((t) => (
        <div className="qrow" key={t.id}>
          <TrackThumb id={t.id} className="qart" alt="" />
          <span className="qtitle" title={t.title}>{t.title}</span>
          <span className="qby">{t.by}</span>
          <span className="qdur mono">{t.durationLabel}</span>
          <button className="qx" onClick={() => send({ type: "unblock", id: t.id })} aria-label="unblock song" title="unblock - it can play again"><i className="fa-solid fa-xmark" aria-hidden="true" /></button>
        </div>
      ))}
      {blocked.length === 0 && <div className="empty">no blocked songs</div>}
      </div>
    </div>
  );
});

function LanQrCard({ url, allowNet }: { url: string; allowNet: boolean }) {
  const [open, setOpen] = React.useState(false);
  React.useEffect(() => { if (!allowNet) setOpen(false); }, [allowNet]);
  const shown = allowNet && open;
  return (
    <div className="lan-qr-card">
      {shown ? (
        <button type="button" className="lan-qr reveal" onClick={() => setOpen(false)} aria-label="hide qr and address" title="click to hide">
          <QRCodeSVG value={url} size={132} marginSize={2} bgColor="#ffffff" fgColor="#101014" level="M" />
        </button>
      ) : (
        <button type="button" className="lan-qr off reveal" onClick={() => allowNet && setOpen(true)} aria-label={allowNet ? "reveal qr and address" : "network is off"} title={allowNet ? "click to reveal" : "turn on network first"}>
          <i className="fa-solid fa-qrcode" />
          <span>{allowNet ? "click to reveal" : "turn on network"}</span>
        </button>
      )}
      {shown ? (
        <a className="lan-qr-url mono" href={url} target="_blank" rel="noreferrer">{url}</a>
      ) : (
        <span className="lan-qr-url mono masked">hidden on this screen</span>
      )}
      <span className="lan-qr-note">{allowNet ? (shown ? "click qr to hide" : "hidden until you click") : "network is off"}</span>
    </div>
  );
}

const SearchBoxM = React.memo(function SearchBox({ send, results, searchQ, notes }: { send: (m: Record<string, unknown>) => void; results: TrackResultShape[]; searchQ: string; notes: Record<string, TrackNote> }) {
  const [q, setQ] = React.useState("");
  const t = React.useRef<number | undefined>(undefined);
  const lastSent = React.useRef("");
  const settledFor = React.useRef("");
  const [noteTick, setNoteTick] = React.useState(0);

  useEffect(() => {
    settledFor.current = q;
  }, [results]);

  // Notes fade on their own so a row does not keep a stale warning on it.
  const noteKeys = Object.keys(notes ?? {});
  useEffect(() => {
    if (noteKeys.length === 0) return;
    const iv = window.setInterval(() => setNoteTick((n) => n + 1), 1000);
    return () => window.clearInterval(iv);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [noteKeys.join(",")]);

  const runSearch = (text: string) => {
    send({ type: "search", q: text });
  };

  // Picking keeps the search up: queue as many as you want, then clear
  // the box with the X when done. Empty box = list hides itself.
  const pick = (r: TrackResultShape, kind: "play" | "queue") => {
    send({ type: kind, id: r.id, title: r.title, channel: r.channel, duration: r.duration });
  };

  const clearBox = () => {
    if (t.current) window.clearTimeout(t.current);
    lastSent.current = "";
    setQ("");
    send({ type: "search", q: "" });
  };

  // Results belong to whatever query the server answered (searchQ), not to
  // whatever is typed now: a slow older answer must never overwrite the
  // current query's list.
  const fresh = searchQ.trim() === q.trim();
  const searching = q.trim().length > 0 && (!fresh || (results.length === 0 && settledFor.current !== q.trim()));
  const noResults = q.trim().length > 0 && fresh && results.length === 0 && settledFor.current === q.trim();
  const shown = fresh ? results : [];

  return (
    <div>
      <div className="searchrow">
        <input
          className="text"
          value={q}
          placeholder="search song..."
          onChange={(e) => {
            const v = e.target.value;
            setQ(v);
            const text = v.trim();
            if (t.current) window.clearTimeout(t.current);
            if (text.length === 0) {
              lastSent.current = "";
              send({ type: "search", q: "" });
              return;
            }
            t.current = window.setTimeout(() => {
              if (text !== lastSent.current) {
                lastSent.current = text;
                runSearch(text);
              }
            }, 250);
          }}
          onKeyDown={(e) => {
            if (e.key === "Enter" && q.trim()) {
              if (t.current) window.clearTimeout(t.current);
              lastSent.current = q.trim();
              runSearch(q.trim());
            }
          }}
        />
        {q.length > 0 && (
          <button className="qx" onClick={clearBox} aria-label="clear search" title="clear search"><i className="fa-solid fa-xmark" aria-hidden="true" /></button>
        )}
      </div>
      {searching && <div className="empty">searching...</div>}
      {noResults && <div className="empty">no results for that</div>}
      {shown.length > 0 && q.trim().length > 0 && (
        <div className="resultlist">
          {shown.map((r) => {
            // Only show a note while it is fresh, so it reads as feedback
            // about what you just did rather than permanent row state.
            const note = (notes ?? {})[r.id];
            const fresh = note && Date.now() - note.at < 8000;
            void noteTick;
            return (
              <div className={"rrow" + (fresh ? " noted" : "")} key={r.id}>
                <TrackThumb id={r.id} className="rart" alt="" />
                <span className="rtitle" title={r.title}>{r.title}</span>
                {fresh ? (
                  <span className={"rnote" + (note.ok ? "" : " bad")} title={note.text}>{note.text}</span>
                ) : (
                  <span className="rchan">{r.channel}</span>
                )}
                <span className="rdur mono">{r.durationLabel}</span>
                <button className="mini" onClick={() => pick(r, "play")} aria-label="play now">{"play"}</button>
                <button className="mini primary" onClick={() => pick(r, "queue")} aria-label="add to queue">{"+ queue"}</button>
              </div>
            );
          })}
        </div>
      )}
    </div>
  );
});

function IconBtn({ title, onClick, children, label, className, pressed }: { title: string; onClick: () => void; children: React.ReactNode; label?: string; className?: string; pressed?: boolean }) {
  return (
    <button className={"icon" + (className ? " " + className : "") + (pressed ? " on" : "")} title={title} onClick={onClick} aria-label={label ?? title} aria-pressed={pressed}>
      {children}
    </button>
  );
}

const FIELD_THEMES: { id: string; name: string }[] = [
  { id: "amber", name: "amber" },
  { id: "rose", name: "rose" },
  { id: "mint", name: "mint" },
  { id: "violet", name: "violet" },
  { id: "blue", name: "blue" },
  { id: "rgb", name: "rgb" },
  { id: "custom", name: "custom" },
];

const CB_MODES: { id: string; name: string }[] = [
  { id: "off", name: "off" },
  { id: "protan", name: "protanopia" },
  { id: "deutan", name: "deuteranopia" },
  { id: "tritan", name: "tritanopia" },
];

function shade(hex: string, amt: number): string {
  const m = /^#?([0-9a-f]{6})$/i.exec(hex.trim());
  if (!m) return hex;
  const n = parseInt(m[1], 16);
  const cl = (v: number) => Math.min(255, Math.max(0, Math.round(v)));
  const r = cl((n >> 16) + amt);
  const g = cl(((n >> 8) & 0xff) + amt);
  const b = cl((n & 0xff) + amt);
  return "#" + ((r << 16) | (g << 8) | b).toString(16).padStart(6, "0");
}

// Accent-filled controls need readable text. Named themes are all light
// enough for the default ink, but a custom picker color can be nearly black.
function readableInk(hex: string): string {
  const m = /^#?([0-9a-f]{6})$/i.exec(hex.trim());
  if (!m) return "#0a0a0c";
  const n = parseInt(m[1], 16);
  const ch = (v: number) => {
    const s = v / 255;
    return s <= 0.03928 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4);
  };
  const L = 0.2126 * ch((n >> 16) & 0xff) + 0.7152 * ch((n >> 8) & 0xff) + 0.0722 * ch(n & 0xff);
  const vsDark = (L + 0.05) / (0.005 + 0.05);
  const vsLight = (1.05) / (L + 0.05);
  return vsDark >= vsLight ? "#0a0a0c" : "#ffffff";
}

const THEME_COLORS: Record<string, string> = {
  amber: "#ff9f1c",
  rose: "#ff5d7a",
  mint: "#3ddc97",
  violet: "#a06bff",
  blue: "#56a6ff",
  rgb: "linear-gradient(90deg, #ff9f1c, #ff5d7a, #a06bff, #56a6ff, #3ddc97)",
};

// The single picked color feeding the CVD conversion: custom picker hex,
// otherwise the named theme's hex. Never a gradient, never empty.
function baseAccent(theme: string, accent: string): string {
  if (theme === "custom") return isHex6(accent) ? accent : "#ff9f1c";
  const c = THEME_COLORS[theme];
  return isHex6(c) ? c : "#ff9f1c";
}

function Overlay({ show, label, role, onBackdrop, children }: {
  show: boolean;
  label: string;
  role?: string;
  onBackdrop?: () => void;
  children: React.ReactNode;
}) {
  const [render, setRender] = React.useState(show);
  const [on, setOn] = React.useState(false);
  // Touch fires emulated mouse events after pointerup: if content collapses
  // under the finger (e.g. clearing the log box), the press can land on the
  // backdrop even though it started inside. Only close when the press both
  // started and ended on the backdrop.
  const downOnBackdrop = React.useRef(false);
  React.useEffect(() => {
    if (show) {
      setRender(true);
      const r = requestAnimationFrame(() => requestAnimationFrame(() => setOn(true)));
      return () => cancelAnimationFrame(r);
    }
    if (!render) return;
    setOn(false);
    const t = window.setTimeout(() => setRender(false), 170);
    return () => window.clearTimeout(t);
  }, [show]);
  if (!render) return null;
  return (
    <div className={"overlay" + (on ? " show" : "")} role={role ?? "dialog"} aria-modal="true" aria-label={label}
      onMouseDown={(e) => { downOnBackdrop.current = e.target === e.currentTarget; }}
      onMouseUp={(e) => {
        if (downOnBackdrop.current && e.target === e.currentTarget) onBackdrop?.();
        downOnBackdrop.current = false;
      }}>
      {children}
    </div>
  );
}

function SetupWizard({ account, app, send, onSkip }: { account: AccountInfo | null; app: AppInfo | null; send: (m: Record<string, unknown>) => void; onSkip: () => void }) {
  const [tw, setTw] = React.useState(account?.twitchChannel ?? "");
  const [tt, setTt] = React.useState(account?.tiktokUser ?? "");
  const [cid, setCid] = React.useState("");
  const [sec, setSec] = React.useState("");
  const [cmd, setCmd] = React.useState(app?.command ?? "!sr");
  const [cook, setCook] = React.useState("");
  const [err, setErr] = React.useState("");

  const save = () => {
    if (!tw.trim() && !tt.trim()) {
      setErr("enter at least your twitch channel or tiktok username");
      return;
    }
    setErr("");
    send({
      type: "config",
      twitchChannel: tw.trim(),
      tiktokUser: tt.trim(),
      twitchClientId: cid.trim(),
      twitchClientSecret: sec.trim(),
      musicCommand: cmd.trim(),
      cookiesFile: cook.trim(),
    });
  };

  return (
    <>
      <div className="modal">
        <div className="modal-head">
          <span className="modal-title">first-time setup</span>
          <button className="modal-close" onClick={onSkip} aria-label="skip setup for now"><i className="fa-solid fa-xmark" aria-hidden="true" /></button>
        </div>
        <div className="modal-body">
          <p className="hint">
            connect your channels and the dashboard comes alive. a <span className="req">*</span> marks the fields that make chat work.
          </p>
          <div className="formrow">
            <label className="field-label" htmlFor="wz-tw">twitch channel <span className="req">*</span></label>
            <input id="wz-tw" className="text" value={tw} onChange={(e) => setTw(e.target.value)} placeholder="yourchannel" autoFocus />
          </div>
          <div className="formrow">
            <label className="field-label" htmlFor="wz-tt">tiktok username <span className="req">*</span></label>
            <input id="wz-tt" className="text" value={tt} onChange={(e) => setTt(e.target.value)} placeholder="yourname" />
            <p className="hint">one is enough, or both. chat and requests work on whichever you fill in.</p>
          </div>
          <div className="formrow">
            <label className="field-label" htmlFor="wz-cid">twitch client id</label>
            <input id="wz-cid" className="text" value={cid} onChange={(e) => setCid(e.target.value)} placeholder="optional - works without it" />
          </div>
          <div className="formrow">
            <label className="field-label" htmlFor="wz-sec">twitch client secret</label>
            <input id="wz-sec" className="text" type="password" value={sec} onChange={(e) => setSec(e.target.value)} placeholder="optional" />
          </div>
          <div className="formrow">
            <label className="field-label" htmlFor="wz-cmd">chat request command</label>
            <input id="wz-cmd" className="text" value={cmd} onChange={(e) => setCmd(e.target.value)} />
          </div>
          <div className="formrow">
            <label className="field-label" htmlFor="wz-cook">youtube cookies file</label>
            <input id="wz-cook" className="text" value={cook} onChange={(e) => setCook(e.target.value)} placeholder="optional - full path to a cookies.txt" />
          </div>
          {err && <div className="form-err">{err}</div>}
          <div className="modal-actions">
            <button className="btn" onClick={save}>save and connect</button>
            <button className="btn ghost" onClick={onSkip}>skip for now</button>
          </div>
        </div>
      </div>
    </>
  );
}

function NumField({ id, value, onChange, min, max }: { id: string; value: string; onChange: (v: string) => void; min: number; max: number }) {
  const step = (d: number) => {
    const n = Math.floor(Number(value));
    const base = Number.isFinite(n) ? n : min;
    onChange(String(Math.min(max, Math.max(min, base + d))));
  };
  return (
    <div className="numwrap">
      <input id={id} className="text" inputMode="numeric" pattern="[0-9]*" value={value} onChange={(e) => onChange(e.target.value)} />
      <div className="numspin" aria-hidden="true">
        <button type="button" tabIndex={-1} onClick={() => step(1)}><i className="fa-solid fa-chevron-up" aria-hidden="true" /></button>
        <button type="button" tabIndex={-1} onClick={() => step(-1)}><i className="fa-solid fa-chevron-down" aria-hidden="true" /></button>
      </div>
    </div>
  );
}

function SettingsModal({ account, app, logs, logError, send, theme, onTheme, accent, onAccent, cbMode, onCbMode, update, onClose }: {
  account: AccountInfo | null;
  app: AppInfo | null;
  logs: string[];
  logError: string | null;
  send: (m: Record<string, unknown>) => void;
  theme: string;
  onTheme: (t: string) => void;
  accent: string;
  onAccent: (c: string) => void;
  cbMode: string;
  onCbMode: (m: string) => void;
  update: UpdateInfo;
  onClose: () => void;
}) {
  const [tab, setTab] = React.useState<"music" | "chat" | "themes" | "network" | "updates" | "logs" | "credits">("music");
  const [tw, setTw] = React.useState(account?.twitchChannel ?? "");
  const [tt, setTt] = React.useState(account?.tiktokUser ?? "");
  const [cid, setCid] = React.useState("");
  const [sec, setSec] = React.useState("");
  const [cmd, setCmd] = React.useState(app?.command ?? "!sr");
  const [cook, setCook] = React.useState("");
  const [maxMin, setMaxMin] = React.useState(String(app?.maxTrackMinutes ?? 10));
  const [maxQ, setMaxQ] = React.useState(String(app?.maxQueueLength ?? 20));
  const [maxQuery, setMaxQuery] = React.useState(String(app?.maxQueryLength ?? 100));
  const [rateLimit, setRateLimit] = React.useState(String(app?.rateLimitSeconds ?? 15));
  const [cooldown, setCooldown] = React.useState(String(app?.globalCooldownSeconds ?? 5));
  const [apiKey, setApiKey] = React.useState("");
  const [allowNet, setAllowNet] = React.useState(app?.allowNetwork ?? false);
  const [port, setPort] = React.useState(String(app?.port ?? 51324));
  const [defVol, setDefVol] = React.useState(String(app?.defaultVolume ?? 25));
  const [xfadeSecs, setXfadeSecs] = React.useState(String(app?.crossfadeSeconds ?? 4));
  const [modVol, setModVol] = React.useState(app?.modVolume ?? true);
  const [modReq, setModReq] = React.useState(app?.modRequests ?? true);
  const [modTrans, setModTrans] = React.useState(app?.modTransport ?? true);
  const [modSkip, setModSkip] = React.useState(app?.modSkip ?? true);
  const [err, setErr] = React.useState("");

  React.useEffect(() => {
    setTw(account?.twitchChannel ?? "");
    setTt(account?.tiktokUser ?? "");
    setCmd(app?.command ?? "!sr");
    if (app) {
      setMaxMin(String(app.maxTrackMinutes ?? 10));
      setMaxQ(String(app.maxQueueLength ?? 20));
      setMaxQuery(String(app.maxQueryLength ?? 100));
      setRateLimit(String(app.rateLimitSeconds ?? 15));
      setCooldown(String(app.globalCooldownSeconds ?? 5));
      setAllowNet(app.allowNetwork ?? false);
      setPort(String(app.port ?? 51324));
      setDefVol(String(app.defaultVolume ?? 25));
      setXfadeSecs(String(app.crossfadeSeconds ?? 4));
      setModVol(app.modVolume ?? true);
      setModReq(app.modRequests ?? true);
      setModTrans(app.modTransport ?? true);
      setModSkip(app.modSkip ?? true);
    }
  }, [account, app]);

  React.useEffect(() => {
    if (tab === "logs") send({ type: "logs" });
  }, [tab]);

  const saveChat = () => {
    setErr("");
    const payload: Record<string, unknown> = {
      type: "config",
      twitchChannel: tw.trim(),
      tiktokUser: tt.trim(),
      twitchClientId: cid.trim(),
      twitchClientSecret: sec.trim(),
      cookiesFile: cook.trim(),
    };
    // Write-only: blank keeps whatever key is already set.
    if (apiKey.trim()) payload.youtubeApiKey = apiKey.trim();
    send(payload);
    setApiKey("");
  };

  const saveNetwork = () => {
    setErr("");
    send({
      type: "config",
      allowNetwork: allowNet,
      port: num(port, 51324),
    });
  };

  const num = (s: string, fallback: number) => {
    const n = Math.floor(Number(s));
    return Number.isFinite(n) ? n : fallback;
  };

  const saveMusic = () => {
    setErr("");
    send({
      type: "config",
      musicCommand: cmd.trim(),
      maxTrackMinutes: num(maxMin, 10),
      maxQueueLength: num(maxQ, 20),
      maxQueryLength: num(maxQuery, 100),
      rateLimitSeconds: num(rateLimit, 15),
      globalCooldownSeconds: num(cooldown, 5),
      defaultVolume: Math.min(100, Math.max(0, num(defVol, 25))),
      crossfadeSeconds: Math.min(12, Math.max(0.5, Number(xfadeSecs) || 4)),
      modVolume: modVol,
      modRequests: modReq,
      modTransport: modTrans,
      modSkip: modSkip,
    });
  };

  return (
    <>
      <div className="modal settings-modal">
        <div className="modal-head">
          <span className="modal-title">settings</span>
          <button className="modal-close" onClick={onClose} aria-label="close settings"><i className="fa-solid fa-xmark" aria-hidden="true" /></button>
        </div>
        <div className="tabs" role="tablist">
          {SETTING_TABS.map((t) => (
            <button key={t} className={"tab" + (tab === t ? " on" : "") + (t === "credits" ? " right" : "")} onClick={() => setTab(t)} role="tab" aria-selected={tab === t}>
              {t}
            </button>
          ))}
        </div>
        <div className={"modal-body" + (tab === "logs" ? " logs-body" : tab === "credits" ? " credits-body" : "")}>
          {tab === "themes" && (
            <>
              <div className="swatches">
                {FIELD_THEMES.map((t) => {
                  const dotBg = t.id === "rgb" ? THEME_COLORS.rgb : t.id === "custom" ? accent : (THEME_COLORS[t.id] ?? accent);
                  return (
                    <button key={t.id} className={"swatch" + (theme === t.id ? " on" : "")} onClick={() => onTheme(t.id)}>
                      <span className="sw-dot" style={{ background: dotBg }} aria-hidden="true" />
                      {t.name}
                    </button>
                  );
                })}
              </div>
              {theme === "custom" && <CustomPicker value={accent} onChange={onAccent} />}
              <div className="formrow" style={{ marginTop: 14 }}>
                <span className="field-label">colorblind mode</span>
                <div className="swatches">
                  {CB_MODES.map((m) => (
                    <button key={m.id} className={"swatch" + (cbMode === m.id ? " on" : "")} onClick={() => onCbMode(m.id)}>
                      {m.name}
                    </button>
                  ))}
                </div>
                <p className="hint">converts your picked accent to the nearest color your deficiency can tell apart. colors that are already safe stay as picked. off restores your theme.</p>
                {cbMode !== "off" && theme !== "rgb" && (() => {
                  const base = baseAccent(theme, accent);
                  const p = cvdPalette(base, cbMode);
                  const same = p.accent.toLowerCase() === base.toLowerCase();
                  return (
                    <div className="cbprev">
                      <span className="cbprev-row">
                        <span className="cb-swatch" style={{ background: base }} title={base} />
                        <span aria-hidden="true">-&gt;</span>
                        <span className="cb-swatch" style={{ background: p.accent }} title={p.accent} />
                        <span className="hint">{same ? "already safe, unchanged" : `shifted from ${base} to ${p.accent}`}</span>
                      </span>
                      <span className="cbprev-row">
                        <span className="hint">as seen with {cbMode}:</span>
                        <span className="cb-swatch" style={{ background: seenAs(p.accent, cbMode) }} title={seenAs(p.accent, cbMode)} />
                        <span className="hint">twitch</span>
                        <span className="cb-swatch" style={{ background: p.tw }} title={p.tw} />
                        <span className="hint">tiktok</span>
                        <span className="cb-swatch" style={{ background: p.tt }} title={p.tt} />
                        <span className="hint">online</span>
                        <span className="cb-swatch" style={{ background: p.ok }} title={p.ok} />
                        <span className="hint">offline</span>
                        <span className="cb-swatch" style={{ background: p.bad }} title={p.bad} />
                      </span>
                    </div>
                  );
                })()}
              </div>
            </>
          )}
          {tab === "chat" && (
            <>
              <div className="formrow">
                <label className="field-label" htmlFor="st-tw">twitch channel <span className="req">*</span></label>
                <input id="st-tw" className="text" value={tw} onChange={(e) => setTw(e.target.value)} placeholder="yourchannel" />
              </div>
              <div className="formrow">
                <label className="field-label" htmlFor="st-tt">tiktok username <span className="req">*</span></label>
                <input id="st-tt" className="text" value={tt} onChange={(e) => setTt(e.target.value)} placeholder="yourname" />
                <p className="hint">one is enough, or both. chat and requests work on whichever you fill in.</p>
              </div>
              <div className="formrow">
                <label className="field-label" htmlFor="st-cid">twitch client id</label>
                <input id="st-cid" className="text" value={cid} onChange={(e) => setCid(e.target.value)} />
              </div>
              <div className="formrow">
                <label className="field-label" htmlFor="st-sec">twitch client secret</label>
                <input id="st-sec" className="text" type="password" value={sec} onChange={(e) => setSec(e.target.value)} />
              </div>
              <div className="formrow">
                <label className="field-label" htmlFor="st-cook">youtube cookies file</label>
                <input id="st-cook" className="text" value={cook} onChange={(e) => setCook(e.target.value)} placeholder="full path to a cookies.txt" />
              </div>
              <div className="formrow">
                <label className="field-label" htmlFor="st-key">youtube player key</label>
                <input id="st-key" className="text" type="password" value={apiKey} onChange={(e) => setApiKey(e.target.value)} placeholder="leave blank to keep what is set" autoComplete="off" />
                <p className="hint"><span className="fpdot" style={{ background: app?.fastPath === "ok" ? "var(--green)" : app?.fastPath === "failing" ? "var(--red)" : "var(--ghost)" }} aria-hidden="true" />{app?.fastPathDetail ?? "checking song resolve health..."}</p>
              </div>
              {err && <div className="form-err">{err}</div>}
              <div className="modal-actions">
                <button className="btn" onClick={saveChat}>save chat</button>
              </div>
            </>
          )}
          {tab === "network" && (
            <>
              <div className="formrow">
                <span className="field-label">phone remote</span>
                <div className="modtoggles">
                  <button className="mini tgl" onClick={() => setAllowNet((v) => !v)} aria-pressed={allowNet} title="open the dashboard to phones on the same wi-fi">allow network</button>
                </div>
                <p className="hint">anyone on the network gets the full dashboard. off keeps it on this pc only.</p>
              </div>
              <div className="formrow">
                <label className="field-label" htmlFor="st-port">port</label>
                <NumField id="st-port" value={port} onChange={setPort} min={1024} max={65535} />
                <p className="hint">the number in the phone address.</p>
              </div>
              {(app?.lanIps ?? []).length > 0 && (
                <div className="formrow">
                  <span className="field-label">open on your phone</span>
                  <p className="hint">one per network address on this PC. use the one on the same Wi-Fi as your phone. click to reveal.</p>
                  <div className="lan-qr-list">
                    {(app?.lanIps ?? []).map((ip) => {
                      const url = "http://" + ip + ":" + (port.trim() || app?.port);
                      return <LanQrCard key={ip} url={url} allowNet={allowNet} />;
                    })}
                  </div>
                </div>
              )}
              <p className="hint">port and network changes need a restart to take effect.</p>
              {err && <div className="form-err">{err}</div>}
              <div className="modal-actions">
                <button className="btn" onClick={saveNetwork}>save network</button>
                <button className="btn ghost" onClick={() => send({ type: "restart" })} title="restarts the whole app">restart app</button>
              </div>
            </>
          )}
          {tab === "music" && (
            <>
              <div className="group">
                <span className="group-label">requests</span>
                <div className="formrow">
                  <label className="field-label" htmlFor="st-cmd2">request word</label>
                  <input id="st-cmd2" className="text" value={cmd} onChange={(e) => setCmd(e.target.value)} placeholder="!sr" />
                  <p className="hint">what viewers type in chat to request a song.</p>
                </div>
                <div className="formrow">
                  <label className="field-label" htmlFor="st-maxquery">longest request text (characters)</label>
                  <NumField id="st-maxquery" value={maxQuery} onChange={setMaxQuery} min={1} max={200} />
                  <p className="hint">request text longer than this gets ignored.</p>
                </div>
              </div>

              <div className="group">
                <span className="group-label">pacing</span>
                <div className="formrow">
                  <label className="field-label" htmlFor="st-rate">wait per viewer (seconds)</label>
                  <NumField id="st-rate" value={rateLimit} onChange={setRateLimit} min={0} max={300} />
                  <p className="hint">how long one viewer waits between their own requests.</p>
                </div>
                <div className="formrow">
<label className="field-label" htmlFor="st-cool">gap between songs (seconds)</label>
              <NumField id="st-cool" value={cooldown} onChange={setCooldown} min={0} max={300} />
                  <p className="hint">breathing room before the next song starts. requests are never dropped because of it - they still queue up.</p>
                </div>
              </div>

              <div className="group">
                <span className="group-label">playback</span>
                <div className="formrow">
                  <label className="field-label" htmlFor="st-defvol">startup volume</label>
                  <NumField id="st-defvol" value={defVol} onChange={setDefVol} min={0} max={100} />
                  <p className="hint">how loud new songs start.</p>
                </div>
                <div className="formrow">
                  <label className="field-label" htmlFor="st-xfade">crossfade length (seconds)</label>
                  <input id="st-xfade" className="text" inputMode="decimal" value={xfadeSecs} onChange={(e) => setXfadeSecs(e.target.value)} placeholder="4" />
                  <p className="hint">overlap between songs, 0.5 to 12.</p>
                </div>
              </div>

              <div className="group">
                <span className="group-label">limits</span>
                <div className="formrow">
                  <label className="field-label" htmlFor="st-maxmin">longest song (minutes)</label>
                  <NumField id="st-maxmin" value={maxMin} onChange={setMaxMin} min={1} max={60} />
                  <p className="hint">requests longer than this get skipped.</p>
                </div>
                <div className="formrow">
                  <label className="field-label" htmlFor="st-maxq">queue limit (songs)</label>
                  <NumField id="st-maxq" value={maxQ} onChange={setMaxQ} min={1} max={100} />
                  <p className="hint">how many songs can wait in line.</p>
                </div>
              </div>

              <div className="group">
                <span className="group-label">mod chat commands</span>
                <div className="formrow">
                  <div className="modtoggles">
                    <button className="mini tgl" onClick={() => setModVol((v) => !v)} aria-pressed={modVol} title={"let mods set volume from chat (!volume " + CHAT_VOL_MIN + "-" + CHAT_VOL_MAX + ")"}>!volume</button>
                    <button className="mini tgl" onClick={() => setModReq((v) => !v)} aria-pressed={modReq} title="let mods open and close requests (!requests on/off)">!requests</button>
                    <button className="mini tgl" onClick={() => setModTrans((v) => !v)} aria-pressed={modTrans} title="let mods pause and resume (!play / !pause)">play/pause</button>
                    <button className="mini tgl" onClick={() => setModSkip((v) => !v)} aria-pressed={modSkip} title="let mods skip and remove songs (!skip / !revoke / !dq)">skip</button>
                  </div>
                  <p className="hint">which chat commands mods can use. off means dashboard-only (you).</p>
                </div>
              </div>
              {err && <div className="form-err">{err}</div>}
              <div className="modal-actions">
                <button className="btn" onClick={saveMusic}>save music settings</button>
              </div>
            </>
          )}
          {tab === "updates" && (() => {
            const st = update?.status ?? "idle";
            const cur = update?.current ? "v" + update.current : "unknown";
            const latest = update?.latest ? "v" + update.latest : "-";
            const busy = st === "checking" || st === "downloading";
            const statusLabel: Record<string, string> = {
              idle: "Idle",
              checking: "Checking for updates",
              downloading: "Downloading update",
              available: "Update ready to install",
              latest: "Up to date",
              error: "Check failed",
              "not-configured": "Not configured",
            };
            const steps = [
              { id: "check", name: "Check", on: st === "checking" || st === "downloading" || st === "available" || st === "latest" || st === "error", live: st === "checking" },
              { id: "download", name: "Download", on: st === "downloading" || st === "available", live: st === "downloading" },
              { id: "ready", name: "Install", on: st === "available", live: st === "available" },
            ];
            return (
              <>
                <div className="logbar">
                  <button className="btn ghost" onClick={() => send({ type: "update", action: "check" })} disabled={busy || st === "available"}>{busy ? "working..." : "check for updates"}</button>
                  {st === "available" && <button className="btn" onClick={() => send({ type: "update", action: "apply" })}>install v{update.latest} and restart</button>}
                </div>
                {st === "not-configured" && <p className="hint">updates are off. set <span className="mono">Updater.Feed</span> in Config.json to a version.json URL to enable them.</p>}
                {st === "error" && <p className="hint">the last check failed. confirm the feed URL and your connection, then try again.</p>}
                <div className="upd-grid" aria-label="update status">
                  <div className="upd-row"><span className="upd-k">current version</span><span className="upd-v mono">{cur}</span></div>
                  <div className="upd-row"><span className="upd-k">latest version</span><span className="upd-v mono">{latest}</span></div>
                  <div className="upd-row"><span className="upd-k">status</span><span className="upd-v"><span className={"upd-pill " + (st === "available" || st === "latest" ? "ok" : st === "error" ? "bad" : busy ? "busy" : "")}>{statusLabel[st] ?? st}</span></span></div>
                  <div className="upd-row"><span className="upd-k">ready to install</span><span className="upd-v">{update?.ready ? "yes" : "no"}</span></div>
                </div>
                <div className="upd-steps" aria-label="update process">
                  {steps.map((s, i) => (
                    <React.Fragment key={s.id}>
                      {i > 0 && <span className={"upd-step-line" + (s.on ? " on" : "")} aria-hidden="true" />}
                      <span className={"upd-step" + (s.on ? " on" : "") + (s.live ? " live" : "")}>
                        <span className="upd-step-dot" aria-hidden="true" />
                        {s.name}
                      </span>
                    </React.Fragment>
                  ))}
                </div>
              </>
            );
          })()}
          {tab === "logs" && (
            <>
              <div className="logbar">
                <button className="btn ghost" onClick={() => send({ type: "logs" })}>refresh</button>
                <ClearChat send={send} msg="logs" action="clear" label="clear" done="cleared" />
              </div>
              {logError && <div className="form-err">{logError}</div>}
              <pre className="logbox mono">{logs.length ? logs.join("\n") : "..."}</pre>
            </>
          )}
          {tab === "credits" && (
            <div className="credits">
              <div className="credits-confetti" aria-hidden="true">
                <i /><i /><i /><i /><i /><i />
                <i /><i /><i /><i /><i /><i />
                <i /><i /><i /><i /><i /><i />
              </div>
              <div className="credits-hero">
                <img className="pfp credits-pfp" src="./pfp.png" alt="Vida" />
                <p className="credits-by">made by <span className="who">Vida.</span></p>
              </div>
              <div className="credits-mid">
                <p className="dayone-head">here since day one</p>
              </div>
              <div className="dayone-row">
                <a className="dayone" href="https://www.tiktok.com/@happylimpleg" target="_blank" rel="noreferrer">
                  <img className="pfp small" src="./dayone-happy.jpeg" alt="HappyLimpLeg" />
                  <span>HappyLimpLeg</span>
                </a>
                <a className="dayone" href="https://www.tiktok.com/@devon8509twitch" target="_blank" rel="noreferrer">
                  <img className="pfp small" src="./dayone-devon.jpeg" alt="Devon" />
                  <span>Devon</span>
                </a>
              </div>
            </div>
          )}
        </div>
      </div>
    </>
  );
}