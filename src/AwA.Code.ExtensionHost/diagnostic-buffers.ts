// Diagnostics are a recent sample, not the extension host's logging backend.
// A fixed slot ring avoids Array.shift() and prevents zero/small chunks from growing the queue.
class BoundedStrings {
	private slots: Array<string | undefined> | undefined;
	private head = 0;
	private count = 0;
	private chars = 0;
	dropped = 0;

	private readonly capacity: number;
	private readonly maxChars: number;
	private readonly keepPartialHead: boolean;

	constructor(capacity: number, maxChars: number, keepPartialHead = false) {
		this.capacity = capacity;
		this.maxChars = maxChars;
		this.keepPartialHead = keepPartialHead;
	}

	append(text: string): void {
		if (text.length === 0) return;
		const slots = this.slots ??= new Array<string | undefined>(this.capacity);
		if (text.length > this.maxChars) {
			let start = text.length - this.maxChars;
			const first = text.charCodeAt(start);
			if (first >= 0xDC00 && first <= 0xDFFF) ++start;
			// Detach from the potentially large V8 backing string after taking the tail.
			text = Buffer.from(text.slice(start), 'utf16le').toString('utf16le');
			// There is now a stream gap; do not concatenate older text across it.
			slots.fill(undefined);
			this.dropped += this.count + 1;
			this.head = this.count = this.chars = 0;
		}
		while (this.count === this.capacity || this.chars + text.length > this.maxChars) {
			const head = slots[this.head]!;
			if (this.keepPartialHead && this.count < this.capacity) {
				let excess = this.chars + text.length - this.maxChars;
				if (excess < head.length) {
					const first = head.charCodeAt(excess);
					if (first >= 0xDC00 && first <= 0xDFFF) ++excess;
					if (excess < head.length) {
						slots[this.head] = head.slice(excess);
						this.chars -= excess;
						++this.dropped;
						break;
					}
				}
			}
			this.chars -= head.length;
			slots[this.head] = undefined;
			this.head = (this.head + 1) % this.capacity;
			--this.count;
			++this.dropped;
		}
		if (text.length === 0) return;
		slots[(this.head + this.count) % this.capacity] = text;
		++this.count;
		this.chars += text.length;
	}

	snapshot<T>(convert: (text: string) => T): T[] {
		const result = new Array<T>(this.count);
		for (let i = 0; i < this.count; i++) result[i] = convert(this.slots![(this.head + i) % this.capacity]!);
		return result;
	}
}

export class DiagnosticTextTail {
	private readonly queue = new BoundedStrings(1024, 64 * 1024, true);
	append(text: string): void { this.queue.append(text); }
	get dropped(): number { return this.queue.dropped; }
	text(): string { return this.queue.snapshot(text => text).join(''); }
}

const diagnosticBudgetExceeded = Symbol('diagnostic entry budget exceeded');

export class RecentDiagnostics<T = unknown> {
	private readonly queue: BoundedStrings;
	private omitted = 0;
	private readonly maxEntryChars: number;

	constructor(capacity: number, maxChars = 128 * 1024, maxEntryChars = 16 * 1024) {
		this.maxEntryChars = maxEntryChars;
		if (maxEntryChars > maxChars) throw new RangeError('Entry budget exceeds queue budget');
		this.queue = new BoundedStrings(capacity, maxChars);
	}

	push(value: T): void {
		// Retain a detached, size-limited diagnostic, not extension-owned object graphs.
		try {
			let budget = this.maxEntryChars;
			const text = JSON.stringify(value, (key, entry: unknown) => {
				budget -= key.length + 1 + (typeof entry === 'string' ? entry.length : 0);
				if (budget < 0) throw diagnosticBudgetExceeded;
				return entry;
			});
			if (text !== undefined && text.length <= this.maxEntryChars) {
				this.queue.append(text);
				return;
			}
		} catch { /* malformed diagnostics must not interrupt the bridge */ }
		++this.omitted;
	}

	get dropped(): number { return this.omitted + this.queue.dropped; }
	snapshot(): T[] { return this.queue.snapshot(text => JSON.parse(text) as T); }
}
