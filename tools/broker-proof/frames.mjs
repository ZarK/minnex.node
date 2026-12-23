// WebSocket frames for the proofs, with node:http alone.
import crypto from "node:crypto";

/** RFC 6455 frames on a socket: a client masks what it sends, a server does not. */
export class Frames {
  constructor(socket, head, masks) {
    this.socket = socket;
    this.masks = masks;
    this.buffer = head;
    this.onMessage = () => {};
    this.onClose = () => {};
    this.closed = false;
    socket.on("data", (data) => {
      this.buffer = Buffer.concat([this.buffer, data]);
      this.read();
    });
    socket.on("error", () => {});
    socket.on("close", () => this.ended());
    this.read();
  }
  ended() {
    if (this.closed) return;
    this.closed = true;
    this.onClose();
  }
  write(opcode, payload) {
    const size = payload.length;
    const head = size < 126 ? [0x80 | opcode, size] : size < 65536 ? [0x80 | opcode, 126, size >> 8, size & 255] : null;
    const header = head ? Buffer.from(head) : Buffer.alloc(10);
    if (!head) {
      header[0] = 0x80 | opcode;
      header[1] = 127;
      header.writeBigUInt64BE(BigInt(size), 2);
    }
    if (!this.masks) return this.socket.write(Buffer.concat([header, payload]));
    header[1] |= 0x80;
    const mask = crypto.randomBytes(4);
    const masked = Buffer.from(payload);
    for (let i = 0; i < masked.length; i++) masked[i] ^= mask[i & 3];
    this.socket.write(Buffer.concat([header, mask, masked]));
  }
  send(event) {
    this.write(1, Buffer.from(JSON.stringify(event)));
  }
  close() {
    this.write(8, Buffer.from([0x03, 0xe8]));
  }
  read() {
    while (this.buffer.length >= 2) {
      const opcode = this.buffer[0] & 15;
      const masked = (this.buffer[1] & 0x80) !== 0;
      let size = this.buffer[1] & 0x7f;
      let at = 2;
      if (size === 126) {
        if (this.buffer.length < 4) return;
        size = this.buffer.readUInt16BE(2);
        at = 4;
      } else if (size === 127) {
        if (this.buffer.length < 10) return;
        size = Number(this.buffer.readBigUInt64BE(2));
        at = 10;
      }
      const mask = masked ? this.buffer.subarray(at, at + 4) : null;
      if (masked) at += 4;
      if (this.buffer.length < at + size) return;
      const payload = Buffer.from(this.buffer.subarray(at, at + size));
      this.buffer = this.buffer.subarray(at + size);
      if (mask) for (let i = 0; i < payload.length; i++) payload[i] ^= mask[i & 3];
      if (opcode === 8) {
        if (this.masks) this.socket.end();
        else {
          this.write(8, payload);
          this.socket.end();
        }
        this.ended();
      } else if (opcode === 1) this.onMessage(JSON.parse(payload.toString()));
    }
  }
}
