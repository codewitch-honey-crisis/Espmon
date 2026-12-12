// The service protocol over the web UI's WebSocket: the same frames the
// application sends over the named pipe (see service_protocol.h). Each
// WebSocket message carries exactly one frame.
import * as P from './protocol/service_protocol_buffers.js';

export const PROTOCOL_VERSION = 4; // SERVICE_PROTOCOL_VERSION

export class ServiceError extends Error {
  constructor(result, message) {
    super(message || `Service error ${result}`);
    this.result = result;
  }
}

export class ServiceClient {
  #socket = null;
  #nextId = 1;
  #pending = new Map(); // requestId -> { frames, resolve, reject, read }
  #handlers = new Map(); // event command -> [fn]
  onclose = null;

  /** Opens the WebSocket and says hello. */
  async connect(url) {
    const socket = new WebSocket(url);
    socket.binaryType = 'arraybuffer';
    await new Promise((resolve, reject) => {
      socket.onopen = resolve;
      socket.onerror = () => reject(new Error('Could not connect'));
    });
    this.#socket = socket;
    socket.onmessage = e => this.#receive(new Uint8Array(e.data));
    socket.onerror = null;
    socket.onclose = () => {
      this.#socket = null;
      for (const p of this.#pending.values()) p.reject(new Error('Disconnected'));
      this.#pending.clear();
      this.onclose?.();
    };
    await this.call(P.ServiceCommand.CmdHello, P.helloRequestWrite, P.helloRequestSize,
      { protocolVersion: PROTOCOL_VERSION, clientName: 'browser' }, P.helloResponseRead);
  }

  close() { this.#socket?.close(); }

  /** Registers a handler for an event (a P.ServiceCommand.Event* value). */
  on(eventCommand, read, fn) {
    const list = this.#handlers.get(eventCommand) ?? [];
    list.push({ read, fn });
    this.#handlers.set(eventCommand, list);
  }

  subscribe(events) {
    return this.call(P.ServiceCommand.CmdSubscribe, P.subscribeRequestWrite, P.subscribeRequestSize,
      { events }, P.emptyResponseRead);
  }

  /**
   * Sends a request and resolves with the decoded response, or an array of them
   * when the service chunks it (FrameFlagMore). Rejects with ServiceError if the
   * service refused it.
   */
  call(command, write, size, request, read) {
    const socket = this.#socket;
    if (!socket) return Promise.reject(new Error('Not connected'));
    let id = this.#nextId++;
    if (this.#nextId > 0xFFFFFFFF) this.#nextId = 1;
    const length = size(request);
    const frame = new Uint8Array(P.FRAME_HEADER_SIZE + length);
    P.frameHeaderWrite({ command, flags: 0, requestId: id, length }, frame, 0);
    if (write(request, frame, P.FRAME_HEADER_SIZE) < 0) return Promise.reject(new Error('Could not encode the request'));
    return new Promise((resolve, reject) => {
      this.#pending.set(id, { frames: [], resolve, reject, read });
      socket.send(frame);
    });
  }

  #receive(bytes) {
    const header = P.frameHeaderRead(bytes, 0);
    if (!header) return;
    const payload = bytes.subarray(P.FRAME_HEADER_SIZE, P.FRAME_HEADER_SIZE + header.length);
    if (header.requestId === 0) {
      for (const h of this.#handlers.get(header.command) ?? []) {
        const e = h.read(payload, 0);
        if (e) h.fn(e);
      }
      return;
    }
    const pending = this.#pending.get(header.requestId);
    if (!pending) return;
    const status = P.statusRead(payload, 0);
    if (!status || status.result !== P.ServiceResult.ResultOk) {
      this.#pending.delete(header.requestId);
      pending.reject(new ServiceError(status?.result ?? -1, status?.message));
      return;
    }
    const decoded = pending.read(payload, 0);
    if (!decoded) {
      this.#pending.delete(header.requestId);
      pending.reject(new Error('Malformed response'));
      return;
    }
    pending.frames.push(decoded);
    if ((header.flags & P.FrameFlags.FrameFlagMore) === 0) {
      this.#pending.delete(header.requestId);
      pending.resolve(pending.frames.length === 1 ? pending.frames[0] : pending.frames);
    }
  }

  // ---- the requests the web UI uses ----

  async screenNames() {
    const r = await this.call(P.ServiceCommand.CmdScreenList, P.emptyRequestWrite, P.emptyRequestSize, {}, P.screenListResponseRead);
    return (Array.isArray(r) ? r : [r]).flatMap(f => f.screens).map(s => s.name);
  }

  async screen(name) {
    return (await this.call(P.ServiceCommand.CmdScreenGet, P.nameKeyWrite, P.nameKeySize, { name }, P.screenResponseRead)).screen;
  }

  /** Attached serial ports and what is on them. */
  async sessions() {
    const r = await this.call(P.ServiceCommand.CmdSessionList, P.emptyRequestWrite, P.emptyRequestSize, {}, P.sessionListResponseRead);
    return (Array.isArray(r) ? r : [r]).flatMap(f => f.sessions);
  }

  /** A device's definition: { name, revision, json }. */
  async device(name) {
    return (await this.call(P.ServiceCommand.CmdDeviceGet, P.nameKeyWrite, P.nameKeySize, { name }, P.deviceResponseRead)).device;
  }

  /** Shows the device's screen number `screenIndex` (in its own list). */
  async setScreen(serialNumber, screenIndex) {
    return (await this.call(P.ServiceCommand.CmdSessionSetScreen, P.sessionSetScreenRequestWrite, P.sessionSetScreenRequestSize,
      { serialNumber, screenIndex }, P.sessionResponseRead)).session;
  }

  /** What a device would show for a screen right now: { format, data }. */
  evaluate(name) {
    return this.call(P.ServiceCommand.CmdScreenEvaluate, P.screenEvaluateRequestWrite, P.screenEvaluateRequestSize,
      { name, json: '' }, P.screenEvaluateResponseRead);
  }
}

export { P };
