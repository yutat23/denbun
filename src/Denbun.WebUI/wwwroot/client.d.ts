/** Preview. Use the declaration and module served by the same Denbun.WebUI version. */
export function createMonitor(options: { url: string | URL; withCredentials?: boolean }): Monitor;

export interface Monitor {
  start(): void;
  stop(): void;
  /** Subscribe to subsequent changes. Call the returned function to unsubscribe. */
  subscribe(listener: (state: Snapshot, change: Change) => void): () => void;
  getSnapshot(): Snapshot;
  /** True after receiving data and while the stream is fresh. */
  isOnline(): boolean;
  /** Estimated server time based on the last update. */
  now(): Date;
}

export type Change =
  | { readonly type: 'connection' | 'warnings' }
  | Readonly<{
      type: 'data';
      reset: boolean;
      restarted: boolean;
      /** First data after a stream interruption or heartbeat timeout. */
      interrupted: boolean;
      /** On reset this contains the retained history, not just new entries. */
      entries: readonly Entry[];
    }>;

export interface Snapshot {
  readonly connection: 'stopped' | 'connecting' | 'online' | 'offline';
  readonly instance: string;
  readonly title: string;
  readonly lastMessageAt: string | null;
  readonly targets: readonly Target[];
  getHistory(targetId?: string): readonly HistoryItem[];
  trace(correlationId: number): readonly Entry[];
}

export type Target = Client | Server;
interface TargetBase {
  readonly id: string;
  readonly name: string;
  readonly address: string;
  readonly connections: number;
  readonly sent: number;
  readonly received: number;
}

export interface Client extends TargetBase {
  readonly kind: 'client';
  readonly state: 'connected' | 'connecting' | 'failing' | 'reconnectStopped' | 'stopped';
  readonly since: string;
  readonly problem?: string;
  readonly reason?: string;
  readonly responseTimeoutMs?: number;
  readonly queued: number;
  readonly dropped: number;
  readonly pending?: Pending;
  readonly notifications: Counters & Readonly<{ queued: number; processingStartedAt?: string }>;
  readonly notificationWarningMs?: number;
  readonly notificationDelayed: boolean;
  readonly pollWarningMs?: number;
  readonly polls: readonly Poll[];
}

interface Counters {
  readonly successCount: number;
  readonly failureCount: number;
  readonly consecutiveFailures: number;
  readonly lastSuccessAt?: string;
  readonly lastFailureAt?: string;
}

export type PollPhase = 'querying' | 'processingResult' | 'processingError';
export type PollState = PollPhase | 'paused' | 'stopped' | 'waiting' | 'first' | 'failed' | 'ok' | 'delayed';
export interface Poll extends Counters {
  readonly id: number;
  readonly name: string;
  readonly status: PollState;
  readonly intervalMs: number;
  readonly isPaused: boolean;
  readonly lastFailure?: 'request' | 'rejected' | 'resultHandler';
  readonly lastFailureReason?: string;
  readonly lastSuccessConnection?: number;
  readonly lastFailureConnection?: number;
  readonly phase?: PollPhase;
  readonly phaseStartedAt?: string;
  readonly activeConnection?: number;
}

type AdmissionFailure = Readonly<{ count: number; lastAt: string }>;
export type EmulatorFault = 'none' | 'silence' | 'delay' | 'invalidReply' | 'disconnect';

export interface Emulator {
  readonly summary?: string;
  readonly canSendInvalidReply?: boolean;
  readonly canFilterOperations?: boolean;
  readonly status: Readonly<{
    appliedCount?: number;
    lastFault?: EmulatorFault;
    rule: Readonly<{
      fault?: EmulatorFault;
      once?: boolean;
      probabilityPercent: number;
      delayMilliseconds?: number;
      operationsOnly?: boolean;
    }>;
  }>;
}

export interface Server extends TargetBase {
  readonly emulator?: Emulator;
  readonly kind: 'server';
  readonly state: 'running' | 'stopped';
  readonly sessions: readonly Session[];
  readonly admission: Readonly<{
    pendingRegistrations?: number;
    connectionLimit?: AdmissionFailure;
    rejected?: AdmissionFailure;
    duplicateId?: AdmissionFailure;
    timedOut?: AdmissionFailure;
    peerClosed?: AdmissionFailure;
    failed?: AdmissionFailure;
  }>;
}

export type Pending = Readonly<{
  since: string;
  size?: number;
  custom?: boolean;
  hex?: string;
  terminators?: readonly string[];
}>;

export type Session = Readonly<{
  id: number;
  terminalId?: string;
  remote: string;
  connectedAt: string;
  sent: number;
  received: number;
  queuedSends: number;
  lastActivity?: string;
  pending?: Pending;
}>;
type Connection = Session & { readonly disconnectedAt: string | null };
export type Terminal = Readonly<{ key: string; latest: Connection; connections: readonly Connection[] }>;

export type Entry = Readonly<{
  seq: number;
  target: string;
  kind: 'connected' | 'connectFailed' | 'disconnected' | 'sending' | 'received' | 'completed' | 'rejected' | 'failed' | 'requestFinished';
  at: string;
  date: Date;
  op?: number;
  correlationId?: number;
  reply?: boolean;
  outcome?: 'succeeded' | 'rejected' | 'notSent' | 'unknown' | 'failed';
  poll?: boolean;
  planned?: number;
  written?: number;
  responseFrames?: number;
  messages?: readonly string[];
  truncated?: boolean;
  text?: string;
  terminator?: string;
  hex?: string;
  size?: number;
  ms?: number;
  reason?: string;
  responseTimeoutMs?: number;
  delivery?: string;
  canceled?: boolean;
  ignored?: boolean;
  request?: boolean;
  raw?: boolean;
  error?: string;
  incomplete?: string;
  session?: number;
  terminalId?: string;
  remote?: string;
  closedSession?: Session;
  count: number;
  since?: string;
  firstSeq?: number;
}>;

export type HistoryItem = Readonly<{
  key: string;
  seq: number;
  version: number;
  target: string;
  date: Date;
}> & (Readonly<{
  type: 'op';
  op: number;
  poll: boolean;
  sent: readonly Entry[];
  received: readonly Entry[];
  result?: Entry;
}> | Readonly<{
  type: 'message' | 'event';
  entry: Entry;
  finished?: Entry;
}>);

export function entriesOf(item: HistoryItem): readonly Entry[];
export function entryOf(item: HistoryItem): Entry;
export function terminalRows(sessions: readonly Session[], items: readonly HistoryItem[], locale?: string): readonly Terminal[];
export function peerTotals(connections: readonly Session[], session?: number | null): { connections: number; sent: number; received: number };
export function matchesPeer(entry: Entry, key: string, session?: number | null): boolean;
export function traceStatus(entries: readonly Entry[]): 'missingResponses' | 'partial' | 'ok';
