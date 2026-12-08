const known = (value, words) => words.includes(value) ? value : "unknown";
const phaseNames = ["waiting","requested","approved","answered","denied"];
const rtcStates = ["new","stable","have-local-offer","have-remote-offer","have-local-pranswer","have-remote-pranswer",
  "gathering","complete","checking","connecting","connected","completed","disconnected","failed","closed","open","closing"];
const errorName = e => known(e?.name, ["Error","TypeError","AbortError","InvalidStateError","InvalidAccessError",
  "OperationError","NotSupportedError","NotAllowedError","NetworkError","SecurityError","SyntaxError","RTCError"]);
const tally = (map, key) => { map[key] = (map[key] ?? 0) + 1; };
const code = (n, min, max) => Number.isInteger(n) && n >= min && n <= max ? n : undefined;

function browserInfo(ua, touch) {
  const ios = ua.match(/(?:iPhone|iPad|iPod).*?(?:OS |iPhone OS )([\d_]+)/);
  const android = ua.match(/Android ([\d.]+)/);
  const platform = ios ? "iOS/iPadOS" : /Macintosh/.test(ua) && touch > 1 ? "iPadOS-desktop-UA" :
    android ? "Android" : /Windows/.test(ua) ? "Windows" : /Macintosh/.test(ua) ? "macOS" :
      /Linux/.test(ua) ? "Linux" : "unknown";
  let browser = "unknown", version;
  for (const [label, token] of [["Edge","EdgiOS|EdgA|Edg"],["Chrome","CriOS|Chrome"],["Firefox","FxiOS|Firefox"],["Safari","Version"]]) {
    const match = ua.match(new RegExp("(?:" + token + ")/([0-9.]{1,20})"));
    if (match) { browser = label; version = match[1]; break; }
  }
  return {platform,osVersion:(ios?.[1] ?? android?.[1])?.slice(0,20).replaceAll("_","."),browser,version};
}

function addressKind(value) {
  if (typeof value !== "string" || !value) return "unavailable";
  if (/\.local\.?$/i.test(value)) return "mdns";
  if (/^\d{1,3}(?:\.\d{1,3}){3}$/.test(value)) {
    const [a,b] = value.split(".").map(Number);
    if (a === 10 || a === 172 && b >= 16 && b <= 31 || a === 192 && b === 168) return "ipv4-private";
    if (a === 100 && b >= 64 && b <= 127) return "ipv4-shared";
    return "ipv4";
  }
  if (value.includes(":") && /^[\da-f:.]+$/i.test(value)) {
    if (/^f[cd]/i.test(value)) return "ipv6-ula";
    if (/^fe[89ab]/i.test(value)) return "ipv6-link-local";
    if (/^[23][\da-f]{3}:/i.test(value)) return "ipv6-global";
    return "ipv6";
  }
  return "other";
}

// Keep derived categories only. Never retain the candidate string, address, port, or SDP.
function candidateKind(c) {
  const fields = c?.candidate?.split(/\s+/) ?? [];
  const type = known(c?.candidateType ?? c?.type ?? fields[7], ["host","srflx","prflx","relay"]);
  const protocol = known((c?.protocol ?? fields[2])?.toLowerCase(), ["udp","tcp"]);
  return [type,protocol,addressKind(c?.address || c?.ip || fields[4])].join("/");
}

function summarizeStats(report) {
  const states = {}, dtls = new Set();
  let local = 0, remote = 0, requestsSent, responsesReceived, selected;
  for (const r of report.values()) {
    if (r.type === "local-candidate") local++;
    if (r.type === "remote-candidate") remote++;
    if (r.type === "candidate-pair") {
      tally(states, known(r.state, ["frozen","waiting","in-progress","failed","succeeded"]));
      if (Number.isSafeInteger(r.requestsSent)) requestsSent = (requestsSent ?? 0) + r.requestsSent;
      if (Number.isSafeInteger(r.responsesReceived)) responsesReceived = (responsesReceived ?? 0) + r.responsesReceived;
    }
    if (r.type === "transport") {
      if (r.dtlsState) dtls.add(known(r.dtlsState,rtcStates));
      const pair = report.get(r.selectedCandidatePairId);
      if (pair) selected = {
        local:candidateKind(report.get(pair.localCandidateId)), remote:candidateKind(report.get(pair.remoteCandidateId))
      };
    }
  }
  return {local,remote,pairs:states,requestsSent,responsesReceived,dtls:[...dtls],selected};
}

export class PairingDiagnostics {
  constructor(mode, env = globalThis) {
    const nav = env.navigator;
    this.started = performance.now();
    this.mode = mode;
    this.environment = {...browserInfo(nav.userAgent,nav.maxTouchPoints), secure:!!env.isSecureContext,
      standalone:nav.standalone === true || !!env.matchMedia?.("(display-mode: standalone)").matches,
      initialVisibility:env.document.hidden ? "background" : "foreground"};
    this.timeline = [];
    this.candidates = {found:{},localSdp:{},remoteSdp:{},published:{},received:{}};
    this.descriptions = {};
    this.rejected = {};
    this.stunErrors = {};
    this.api = {};
    this.outcome = "in-progress";
  }
  ms() { return Math.round(performance.now() - this.started); }
  event(step, value) {
    if (this.timeline.length < 80) this.timeline.push({ms:this.ms(),step,value});
  }
  phase(value) {
    if (this.lastPhase === value) return;
    this.lastPhase = known(value,phaseNames);
    this.event("worker-phase",this.lastPhase);
  }
  rtcState(pc) {
    this.features ??= {candidateErrors:"onicecandidateerror" in pc, stats:typeof pc.getStats === "function"};
    const state = {signaling:known(pc.signalingState,rtcStates),gathering:known(pc.iceGatheringState,rtcStates),
      ice:known(pc.iceConnectionState,rtcStates),peer:known(pc.connectionState,rtcStates)};
    if (JSON.stringify(state) !== JSON.stringify(this.state)) {
      this.state = state;
      this.event("rtc-state",state);
    }
  }
  candidate(group, c) {
    if (c?.candidate) {
      const map = this.candidates[group];
      if ((group === "found" || group === "received") && Object.keys(map).length === 0)
        this.event("first-candidate",group);
      tally(map,candidateKind(c));
    }
  }
  sdp(group, sdp) {
    this.candidates[group] = {};
    this.descriptions[group] = {dtlsRole:known(/^a=setup:(\w+)/m.exec(sdp)?.[1],["actpass","active","passive","holdconn"]),
      trickle:/^a=ice-options:[^\r\n]*\btrickle\b/m.test(sdp), sctpPort:/^a=sctp-port:\d+/m.test(sdp)};
    for (const line of sdp.split(/\r?\n/)) {
      if (line.startsWith("a=candidate:")) this.candidate(group,{candidate:line.slice(2)});
    }
  }
  stunError(event) {
    const server = event.url === "stun:stun.cloudflare.com:3478" ? "cloudflare" :
      event.url === "stun:stun.l.google.com:19302" ? "google" : "unspecified";
    tally(this.stunErrors,server + "/" + (code(event.errorCode,300,799) ?? "unknown"));
  }
  request(route, result, ms) {
    const row = this.api[route] ??= {count:0};
    row.count++;
    row.last = code(result,100,599) ?? known(result,["aborted","fetch-error","timeout","invalid-json"]);
    row.lastMs = ms;
    if (route !== "status" || !(typeof row.last === "number" && row.last < 400))
      this.event("api-" + route,{result:row.last,ms});
  }
  async stage(label, fn) {
    this.event(label,"start");
    try {
      const result = await fn();
      this.event(label,"ok");
      return result;
    } catch (e) {
      this.failure(label,e);
      throw e;
    }
  }
  failure(label,e) { this.event(label,errorName(e)); }
  reject(e) { tally(this.rejected,errorName(e)); }
  async sample(pc) {
    if (this.sampling || !pc || pc.signalingState === "closed") return;
    this.sampling = true;
    const ms = this.ms();
    try {
      const report = await pc.getStats();
      // Some browsers return an empty report while the timed-out peer closes.
      if (report.size === 0 && this.stats) return;
      const snapshot = summarizeStats(report);
      if (!snapshot.selected) {
        const pair = pc.sctp?.transport?.iceTransport?.getSelectedCandidatePair?.();
        if (pair) snapshot.selected = {local:candidateKind(pair.local),remote:candidateKind(pair.remote)};
      }
      this.stats = {ms,...snapshot,sctp:known(pc.sctp?.state,rtcStates)};
      const peak = this.statsPeak ??= {};
      const pairs = Object.values(snapshot.pairs).reduce((sum,count) => sum + count,0);
      // A failed transport can drop candidate/pair rows before the final report.
      // Keep maxima separately; missing counters aren't evidence of zero packets.
      for (const [key,value] of Object.entries({
        local:snapshot.local,remote:snapshot.remote,pairs,
        requestsSent:snapshot.requestsSent,responsesReceived:snapshot.responsesReceived
      })) {
        if (value !== undefined && (peak[key] === undefined || value > peak[key])) peak[key] = value;
      }
    }
    catch (e) { this.statsError = errorName(e); }
    finally { this.sampling = false; }
  }
  format(appVersion) {
    return JSON.stringify({schema:"campuslink-pairing/1",appVersion,environment:this.environment,mode:this.mode,
      outcome:this.outcome,elapsedMs:this.finishedMs ?? this.ms(),negotiation:this.negotiation,api:this.api,
      descriptions:this.descriptions,candidates:this.candidates,rejected:this.rejected,stunErrors:this.stunErrors,
      features:this.features,state:this.state,
      stats:this.stats,statsPeak:this.statsPeak,statsError:this.statsError,timeline:this.timeline},null,2);
  }
}
