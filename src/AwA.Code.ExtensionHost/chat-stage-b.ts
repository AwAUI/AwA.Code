// Compiled into a separate development-only bundle. No production proposal grants.
import { randomUUID } from 'node:crypto';
import { CancellationToken } from '@code-oss/vs/base/common/cancellation.js';
import { URI, type UriComponents } from '@code-oss/vs/base/common/uri.js';
import { ExtensionIdentifier, type IExtensionDescription } from '@code-oss/vs/platform/extensions/common/extensions.js';
import { ExtHostContext, type IChatSessionItemsChange } from '@code-oss/vs/workbench/api/common/extHost.protocol.js';
import { globMatchesResource } from '@code-oss/vs/workbench/services/editor/common/editorResolverService.js';
import { ActivationKind } from '@code-oss/vs/workbench/services/extensions/common/extensions.js';
import type { RPCProtocol } from '@code-oss/vs/workbench/services/extensions/common/rpcProtocol.js';

type EditorContribution = { viewType: string; displayName: string; priority?: string; selector?: { filenamePattern?: string }[] };
type SessionContribution = { type: string; displayName: string; alternativeIds?: string[] };
type Declaration = {
	sessions: SessionContribution[];
	editors: EditorContribution[];
	newMenu: { command: string; when?: string }[];
};
type SessionRow = { uri: string; item: { label: string } };
type Controller = { owner: string; type: string; supportsResolve: boolean; items: Map<string, SessionRow>;
	revision: number; chars: number; snapshot?: SessionRow[] };
type Editor = { owner: string; contribution: EditorContribution; options: { retainContextWhenHidden?: boolean }; serializes: boolean };
type OpenEditor = { key: string; resource: URI; viewType: string; handle: string; owner: string };
type Hooks = {
	event: (method: string, value: Record<string, unknown>) => void;
	showEditor: (handle: string, value: Record<string, unknown>) => void;
	revealEditor: (handle: string, preserveFocus: boolean) => void;
	closeEditor: (handle: string) => Promise<void>;
	runCommand: (id: string) => Promise<unknown>;
};

const MAX_ITEMS = 4096;
const MAX_LIST_CHARS = 256 * 1024;

export function stageBDevelopmentExtension(extension: IExtensionDescription): boolean {
	const id = ExtensionIdentifier.toKey(extension.identifier);
	return extension.isUnderDevelopment && (id === 'openai.chatgpt' && extension.version === '26.51212.32238'
		|| id === 'awacode.chat-stage-b-fixture' && extension.version === '0.0.1');
}

export function stageBActivationEvents(extension: IExtensionDescription): string[] {
	const c = declarations(extension);
	return [...c.sessions.map(s => `onChatSession:${s.type}`), ...c.editors.map(e => `onCustomEditor:${e.viewType}`)];
}

function declarations(extension: IExtensionDescription): Declaration {
	const c = extension.contributes as unknown as {
		chatSessions?: SessionContribution[]; customEditors?: EditorContribution[];
		menus?: { 'chatSessions/newSession'?: Declaration['newMenu'] };
	} | undefined;
	return {
		sessions: (c?.chatSessions ?? []).filter(s => typeof s?.type === 'string' && typeof s.displayName === 'string'),
		editors: (c?.customEditors ?? []).filter(e => typeof e?.viewType === 'string' && typeof e.displayName === 'string'),
		newMenu: c?.menus?.['chatSessions/newSession'] ?? [],
	};
}

/** A bounded working set for the Sessions list and single-view, read-only virtual documents. */
export class ChatStageB {
	private readonly declarations = new Map<string, Declaration>();
	private readonly controllers = new Map<number, Controller>();
	private revision = 0;
	private readonly editors = new Map<string, Editor>();
	private readonly opening = new Map<string, Promise<OpenEditor>>();
	private readonly opened = new Map<string, OpenEditor>();
	private readonly closing = new Map<string, Promise<void>>();

	constructor(private readonly rpc: RPCProtocol, extensions: Iterable<IExtensionDescription>, private readonly hooks: Hooks) {
		for (const extension of extensions) {
			if (stageBDevelopmentExtension(extension)) this.declarations.set(ExtensionIdentifier.toKey(extension.identifier), declarations(extension));
		}
	}

	readonly sessionsActor = {
		$registerChatSessionItemController: (handle: number, type: string, supportsResolve: boolean, ownerId: string) => {
			const owner = ownerId?.toLowerCase();
			if (!this.declarations.get(owner)?.sessions.some(s => s.type === type) || this.controllers.has(handle)
				|| [...this.controllers.values()].some(c => c.type === type)) throw new Error('Rejected chat session controller registration');
			this.controllers.set(handle, { owner, type, supportsResolve, items: new Map(), revision: ++this.revision, chars: 0 });
			this.changed(type);
		},
		$unregisterChatSessionItemController: (handle: number) => {
			const controller = this.controllers.get(handle);
			if (controller && this.controllers.delete(handle)) this.changed(controller.type);
		},
		$updateChatSessionItemControllerCapabilities: (handle: number, supportsResolve: boolean) => {
			this.controller(handle).supportsResolve = supportsResolve;
		},
		$updateChatSessionItems: (handle: number, change: IChatSessionItemsChange) => this.updateItems(handle, change),
		$addOrUpdateChatSessionItem: (handle: number, item: IChatSessionItemsChange['addedOrUpdated'][number]) => this.updateItems(handle, { addedOrUpdated: [item], removed: [] }),
		$onDidCommitChatSessionItem: (handle: number, original: UriComponents, modified: UriComponents) => {
			const controller = this.controller(handle);
			const before = this.resource(controller.type, original).toString();
			const after = this.resource(controller.type, modified).toString();
			if (before === after) return;
			const prior = controller.items.get(before);
			const migrate = prior && !controller.items.has(after);
			if (migrate && (after.length > 4096 || controller.chars - before.length + after.length > MAX_LIST_CHARS))
				throw new Error('Committed session exceeds the session list budget');
			if (prior) {
				controller.items.delete(before);
				controller.chars -= before.length + prior.item.label.length;
				if (migrate) {
					controller.items.set(after, { uri: after, item: prior.item });
					controller.chars += after.length + prior.item.label.length;
				}
			}
			this.hooks.event('chatStageB/committed', { type: controller.type, original: before, modified: after });
			if (prior) this.invalidate(controller);
		},
	};

	readonly editorsActor = {
		$registerCustomEditorProvider: (extension: { id: { value: string } }, viewType: string,
			options: Editor['options'], _capabilities: unknown, _multi: boolean, serializes: boolean, readonlyProvider: boolean) => {
			const owner = ExtensionIdentifier.toKey(extension.id.value);
			const contribution = this.declarations.get(owner)?.editors.find(e => e.viewType === viewType);
			if (!contribution || !readonlyProvider || this.editors.has(viewType)) throw new Error('Rejected read-only custom editor registration');
			this.editors.set(viewType, { owner, contribution, options, serializes });
		},
		$unregisterEditorProvider: (viewType: string) => {
			if (!this.editors.delete(viewType)) return;
			for (const editor of [...this.opened.values()]) {
				if (editor.viewType === viewType) void this.hooks.closeEditor(editor.handle).catch(() => undefined);
			}
		},
	};

	types() {
		return [...this.declarations].flatMap(([owner, d]) => d.sessions.map(s => ({ owner, type: s.type, label: s.displayName })));
	}

	private declarationFor(type: string) {
		const choices = this.types().filter(t => t.type === type || this.declarations.get(t.owner)?.sessions
			.some(s => s.type === t.type && s.alternativeIds?.includes(type)));
		if (choices.length !== 1) throw new Error('Unknown or conflicting chat session contribution');
		return choices[0];
	}

	private changed(type: string) { this.hooks.event('chatStageB/changed', { type }); }

	private controller(handle: number) {
		const c = this.controllers.get(handle);
		if (!c) throw new Error('Unknown chat session controller');
		return c;
	}

	private resource(type: string, value: UriComponents) {
		const uri = URI.revive(value);
		if (uri.scheme !== type) throw new Error('Session URI scheme does not match its contribution');
		return uri;
	}

	private invalidate(controller: Controller) {
		controller.snapshot = undefined;
		controller.revision = ++this.revision;
		this.changed(controller.type);
	}

	private updateItems(handle: number, change: IChatSessionItemsChange) {
		const controller = this.controller(handle);
		if (change.removed.length > MAX_ITEMS || change.addedOrUpdated.length > MAX_ITEMS) throw new Error('Session delta too large');
		const items = controller.items;
		// Validate atomically without cloning the entire live map for a one-row update.
		const removals = change.removed.length ? new Set(change.removed.map(uri => this.resource(controller.type, uri).toString())) : undefined;
		const upserts = new Map<string, string>();
		for (const item of change.addedOrUpdated) {
			if (typeof item.label !== 'string') throw new Error('Invalid session label');
			const uri = this.resource(controller.type, item.resource).toString();
			const label = item.label;
			if (uri.length > 4096 || label.length > 1024) throw new Error('Session row too large');
			upserts.set(uri, label);
		}
		let size = items.size;
		let chars = controller.chars;
		if (removals) for (const uri of removals) {
			const previous = items.get(uri);
			if (previous) { --size; chars -= uri.length + previous.item.label.length; }
		}
		for (const [uri, label] of upserts) {
			const previous = removals?.has(uri) ? undefined : items.get(uri);
			if (previous) chars += label.length - previous.item.label.length;
			else { ++size; chars += uri.length + label.length; }
		}
		if (size > MAX_ITEMS || chars > MAX_LIST_CHARS) throw new Error('Session list too large');
		let dirty = false;
		if (removals) for (const uri of removals) if (items.delete(uri)) dirty = true;
		for (const [uri, label] of upserts) {
			if (items.get(uri)?.item.label === label) continue;
			items.set(uri, { uri, item: { label } });
			dirty = true;
		}
		if (dirty) {
			controller.chars = chars;
			this.invalidate(controller);
		}
	}

	private async activation(event: string) {
		await this.rpc.getProxy(ExtHostContext.ExtHostExtensionService).$activateByEvent(event, ActivationKind.Normal);
	}

	private async itemProvider(type: string) {
		const declaration = this.declarationFor(type);
		let found = [...this.controllers].find(([, c]) => c.type === declaration.type && c.owner === declaration.owner);
		if (!found) {
			await this.activation(`onChatSession:${declaration.type}`);
			found = [...this.controllers].find(([, c]) => c.type === declaration.type && c.owner === declaration.owner);
		}
		if (!found) throw new Error('Extension did not register a session item provider');
		return found;
	}

	async list(type: string, refresh: boolean, knownRevision?: number) {
		const [handle, controller] = await this.itemProvider(type);
		if (refresh) await this.rpc.getProxy(ExtHostContext.ExtHostChatSessions).$refreshChatSessionItems(handle, CancellationToken.None);
		if (this.controllers.get(handle) !== controller) throw new Error('Session controller was disposed');
		const { revision } = controller;
		if (knownRevision === revision) return { type: controller.type, revision };
		return { type: controller.type, revision, items: controller.snapshot ??= [...controller.items.values()] };
	}

	async resolve(type: string, resource: string) {
		const [handle, controller] = await this.itemProvider(type);
		const uri = this.resource(controller.type, URI.parse(resource, true));
		let item = controller.items.get(uri.toString());
		if (item && controller.supportsResolve) {
			const resolved = await this.rpc.getProxy(ExtHostContext.ExtHostChatSessions).$resolveChatSessionItem(handle, uri, CancellationToken.None);
			if (resolved && this.controllers.get(handle) === controller && this.resource(controller.type, resolved.resource).toString() === uri.toString()) return { item: resolved };
		}
		return { item: item?.item };
	}

	async create(type: string) {
		const d = this.declarationFor(type);
		await this.itemProvider(d.type);
		const menu = this.declarations.get(d.owner)?.newMenu.find(m => !m.when || m.when === `chatSessionType == ${d.type}`);
		if (!menu) throw new Error('This probe session type has no matching new-session command');
		return { command: menu.command, result: await this.hooks.runCommand(menu.command) };
	}

	async openSession(type: string, value: string) {
		const d = this.declarationFor(type);
		const [, controller] = await this.itemProvider(d.type);
		const resource = this.resource(d.type, URI.parse(value, true));
		const item = controller.items.get(resource.toString());
		if (!item) throw new Error('Unknown session item');
		const editor = this.declarations.get(d.owner)?.editors.find(e => (e.priority ?? 'default') === 'default' && this.matches(e, resource));
		if (!editor) throw new Error('No matching custom editor for this session item');
		return this.open(resource, editor.viewType, item.item.label, false);
	}

	private matches(editor: EditorContribution, resource: URI) {
		return editor.selector?.some(s => s.filenamePattern && globMatchesResource(s.filenamePattern, resource)) ?? false;
	}

	canOpen(resource: URI, viewType: string) {
		return [...this.declarations.values()].some(d => d.sessions.some(s => s.type === resource.scheme)
			&& d.editors.some(e => e.viewType === viewType && this.matches(e, resource)));
	}

	async open(resource: URI, viewType: string, title?: string, preserveFocus = false, position = 0): Promise<OpenEditor> {
		if (!this.canOpen(resource, viewType)) throw new Error('Resource does not match a declared probe editor');
		const key = JSON.stringify([viewType, resource.toString()]);
		await this.closing.get(key);
		const existing = this.opening.get(key);
		if (existing) {
			const editor = await existing;
			this.hooks.revealEditor(editor.handle, preserveFocus);
			return editor;
		}
		if (this.opening.size >= 32) throw new Error('Too many open probe custom editors');
		const pending = this.openDocument(resource, viewType, key, title, preserveFocus, position);
		this.opening.set(key, pending);
		try { return await pending; }
		catch (error) { this.opening.delete(key); throw error; }
	}

	private async openDocument(resource: URI, viewType: string, key: string, title: string | undefined, preserveFocus: boolean, position: number) {
		if (!this.editors.has(viewType)) await this.activation(`onCustomEditor:${viewType}`);
		const provider = this.editors.get(viewType);
		if (!provider || !this.matches(provider.contribution, resource)
			|| !this.declarations.get(provider.owner)?.sessions.some(s => s.type === resource.scheme)) throw new Error('Custom editor provider unavailable');
		const proxy = this.rpc.getProxy(ExtHostContext.ExtHostCustomEditors);
		const document = await proxy.$createCustomDocument(resource, viewType, undefined, undefined, CancellationToken.None);
		if (document.editable || this.editors.get(viewType) !== provider) {
			await proxy.$disposeCustomDocument(resource, viewType);
			throw new Error('Custom editor is editable or has unregistered');
		}
		const handle = randomUUID();
		const editor = { key, resource, viewType, handle, owner: provider.owner };
		const label = title ?? provider.contribution.displayName;
		this.opened.set(handle, editor);
		try {
			this.hooks.showEditor(handle, { extensionId: provider.owner, resource: resource.toString(), viewType, title: label,
				preserveFocus, viewColumn: position, retainContextWhenHidden: !!provider.options.retainContextWhenHidden,
				serializeBuffersForPostMessage: provider.serializes });
			await proxy.$resolveCustomEditor(resource, handle, viewType, {
				title: label, contentOptions: {}, options: provider.options, active: !preserveFocus,
			}, position, CancellationToken.None);
			if (this.opened.get(handle) !== editor) throw new Error('Custom editor closed before it resolved');
			return editor;
		} catch (error) {
			if (this.opened.has(handle)) await this.hooks.closeEditor(handle).catch(() => undefined);
			throw error;
		}
	}

	async release(handle: string, disposePanel: () => Promise<void>) {
		const editor = this.opened.get(handle);
		if (!editor) return disposePanel();
		this.opened.delete(handle);
		this.opening.delete(editor.key);
		const pending = (async () => {
			try { await disposePanel(); }
			finally { await this.rpc.getProxy(ExtHostContext.ExtHostCustomEditors).$disposeCustomDocument(editor.resource, editor.viewType); }
		})();
		this.closing.set(editor.key, pending);
		try { await pending; } finally { this.closing.delete(editor.key); }
	}
}
