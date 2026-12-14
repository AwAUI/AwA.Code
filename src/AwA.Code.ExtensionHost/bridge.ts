// Production TypeScript compatibility bridge speaking the exact locked MIT Code OSS
// PersistentProtocol + RPCProtocol to the real Code OSS ExtensionHostProcess,
// and a versioned bidirectional NDJSON protocol (Protocol v2) over stdin/stdout to AwA.Code (.NET).

import { spawn, type ChildProcess } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import * as net from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import * as readline from 'node:readline';
import { fileURLToPath } from 'node:url';

import { VSBuffer } from '@code-oss/vs/base/common/buffer.js';
import type { CancellationToken } from '@code-oss/vs/base/common/cancellation.js';
import type { IMarkdownString } from '@code-oss/vs/base/common/htmlContent.js';
import { URI, type UriComponents } from '@code-oss/vs/base/common/uri.js';
import { PersistentProtocol } from '@code-oss/vs/base/parts/ipc/common/ipc.net.js';
import { NodeSocket } from '@code-oss/vs/base/parts/ipc/node/ipc.net.js';
import type { ISingleEditOperation } from '@code-oss/vs/editor/common/core/editOperation.js';
import type { IRange } from '@code-oss/vs/editor/common/core/range.js';
import { type ISelection, Selection } from '@code-oss/vs/editor/common/core/selection.js';
import type { ISerializedModelContentChangedEvent } from '@code-oss/vs/editor/common/textModelEvents.js';
import type { IAccessibilityInformation } from '@code-oss/vs/platform/accessibility/common/accessibility.js';
import type { IConfigurationChange, IConfigurationModel, IOverrides } from '@code-oss/vs/platform/configuration/common/configuration.js';
import { ExtensionIdentifier, type IExtensionDescription, TargetPlatform } from '@code-oss/vs/platform/extensions/common/extensions.js';
import { type ILoggerOptions, LogLevel } from '@code-oss/vs/platform/log/common/log.js';
import type { IPickOptions } from '@code-oss/vs/platform/quickinput/common/quickInput.js';
import { WorkbenchMode } from '@code-oss/vs/platform/workspace/common/workspace.js';
import {
	ExtHostContext,
	type IApplyEditsOptions,
	type ICommandDto,
	type IConfigurationInitData,
	type IDocumentsAndEditorsDelta,
	type IEditorPropertiesChangeData,
	type IInputBoxOptions,
	type IModelAddedData,
	type IProgressOptionsDto,
	type IProgressStepDto,
	type IResolvedTextEditorConfiguration,
	type ITextDocumentShowOptions,
	type ITextEditorAddData,
	type ITextEditorPositionData,
	type IWorkspaceEditDto,
	type IWorkspaceEditStepDto,
	MainContext,
	type MainThreadMessageOptions,
	type TransferInputBox,
	type TransferQuickInput,
	type TransferQuickInputButton,
	type TransferQuickPick,
	type TransferQuickPickItem,
	type TransferQuickPickItemOrSeparator,
} from '@code-oss/vs/workbench/api/common/extHost.protocol.js';
import type { IRevealOptions, ITreeItem, IViewBadge } from '@code-oss/vs/workbench/common/views.js';
import { IPCExtHostConnection } from '@code-oss/vs/workbench/services/extensions/common/extensionHostEnv.js';
import {
	createMessageOfType,
	type IExtensionHostInitData,
	isMessageOfType,
	MessageType,
	UIKind,
} from '@code-oss/vs/workbench/services/extensions/common/extensionHostProtocol.js';
import { ActivationKind } from '@code-oss/vs/workbench/services/extensions/common/extensions.js';
import { ProxyIdentifier, SerializableObjectWithBuffers } from '@code-oss/vs/workbench/services/extensions/common/proxyIdentifier.js';
import { RPCProtocol } from '@code-oss/vs/workbench/services/extensions/common/rpcProtocol.js';

const PROTOCOL_VERSION = 2;

const BRIDGE_CAPABILITIES = [
	'bidirectionalCallbacks',
	'commandLifecycleEvents',
	'documentsAndEditorsDelta',
	'reverseWorkspaceEdit',
	'reverseTextEditorEdit',
	'showTextDocument',
	'requestCancellation',
	'workbenchCommandCallback',
	'documentOpenCallback',
	'quickPick',
	'layeredConfiguration',
	'inputBox',
	'quickInputSessions',
	'statusBar',
	'treeViews',
	'messages',
	'progress',
	'outputChannels',
] as const;

const CAPABILITY_SET = new Set<string>(BRIDGE_CAPABILITIES);

// Upstream numeric values locked to commit c1c08d4bc39acf595a956a93846b9cd257d466af
const UPSTREAM_EOL_LF = 0; // EndOfLineSequence.LF
const UPSTREAM_EOL_CRLF = 1; // EndOfLineSequence.CRLF
const DEFAULT_CURSOR_STYLE_LINE = 1; // TextEditorCursorStyle.Line
const DEFAULT_LINE_NUMBERS_ON = 1; // RenderLineNumbersType.On
const OUTPUT_UPDATE_APPEND = 1; // OutputChannelUpdateMode.Append
const OUTPUT_UPDATE_REPLACE = 2; // OutputChannelUpdateMode.Replace
const OUTPUT_UPDATE_CLEAR = 3; // OutputChannelUpdateMode.Clear
const MAX_OUTPUT_CHANNEL_BUFFER_BYTES = 2 * 1024 * 1024;

const bridgeDir = fileURLToPath(new URL('.', import.meta.url));
const defaultExtHostScript = resolve(bridgeDir, 'extHostProcess.mjs');
const defaultManifestPath = resolve(bridgeDir, 'manifest.json');

interface InboundRequestMessage {
	kind?: 'request';
	generation?: number;
	id: number;
	method: string;
	params?: Record<string, unknown>;
}

interface InboundCallbackResponseMessage {
	kind: 'callbackResponse';
	generation?: number;
	id: number;
	ok: boolean;
	result?: unknown;
	error?: { code?: string; message?: string };
}

interface InboundCancelMessage {
	kind: 'cancel';
	generation?: number;
	id: number;
}

interface InboundNotificationMessage {
	kind: 'notification';
	generation?: number;
	method: string;
	params?: Record<string, unknown>;
}

type InboundMessage =
	| InboundRequestMessage
	| InboundCallbackResponseMessage
	| InboundCancelMessage
	| InboundNotificationMessage;

interface OutboundResponse {
	kind: 'response';
	generation: number;
	id: number;
	ok: boolean;
	result?: unknown;
	error?: { code: string; message: string; stack?: string };
}

interface OutboundCallback {
	kind: 'callback';
	generation: number;
	id: number;
	method: string;
	params: Record<string, unknown>;
}

interface OutboundEvent {
	kind: 'event';
	generation: number;
	event: string;
	params: Record<string, unknown>;
}

interface WireWorkspaceFolderData {
	uri: string;
	name?: string;
	index?: number;
}

interface WireConfigurationOverride {
	identifiers: string[];
	values: Record<string, unknown>;
}

interface WireConfigurationModelData {
	values?: Record<string, unknown>;
	overrides?: WireConfigurationOverride[];
}

interface WireFolderConfigurationData {
	folderUri: string;
	folderName?: string | null;
	model: WireConfigurationModelData;
}

interface WireConfigurationSnapshot {
	defaults?: WireConfigurationModelData | null;
	userLocal?: WireConfigurationModelData | null;
	workspace?: WireConfigurationModelData | null;
	folders?: WireFolderConfigurationData[] | null;
	application?: WireConfigurationModelData | null;
	policy?: WireConfigurationModelData | null;
	scopes?: Record<string, number> | null;
}

interface WireConfigurationLanguageChange {
	languageId: string;
	keys: string[];
}

interface WireConfigurationChange {
	keys?: string[];
	overrides?: WireConfigurationLanguageChange[];
}

interface InitializeParams {
	extensionPaths?: string[];
	developmentExtensionPaths?: string[];
	workspaceFolder?: string;
	workspaceFolders?: WireWorkspaceFolderData[];
	initialConfiguration?: WireConfigurationSnapshot | null;
	dataDir?: string;
	extHostScript?: string;
	startupTimeoutMs?: number;
	callbackTimeoutMs?: number;
	generation?: number;
	clientProtocolVersion?: number;
	minProtocolVersion?: number;
	requiredCapabilities?: string[];
}

interface ExecuteCommandParams {
	command: string;
	args?: unknown[];
}

interface SyncDocumentOpenParams {
	uri: string;
	languageId: string;
	versionId: number;
	lines: string[];
	eol: string;
	isDirty: boolean;
	encoding?: string;
	isReadonly?: boolean;
}

interface SyncDocumentChangeParams {
	uri: string;
	versionId: number;
	eol: string;
	isDirty: boolean;
	isUndoing?: boolean;
	isRedoing?: boolean;
	isFlush?: boolean;
	isEolChange?: boolean;
	changes: Array<{
		range: IRange;
		rangeOffset: number;
		rangeLength: number;
		text: string;
	}>;
}

interface SyncDocumentCloseParams {
	uri: string;
}

interface SyncDocumentSavedParams {
	uri: string;
	isDirty?: boolean;
}

interface WireEditorOptions {
	tabSize?: number;
	indentSize?: number;
	insertSpaces?: boolean;
	cursorStyle?: number;
	lineNumbers?: number;
}

interface WireTextEditorAddData {
	id: string;
	documentUri: string;
	selections: ISelection[];
	visibleRanges: IRange[];
	viewColumn?: number | null;
	options?: WireEditorOptions | null;
}

interface SyncDocumentsAndEditorsDeltaParams {
	removedDocuments?: string[];
	addedDocuments?: SyncDocumentOpenParams[];
	removedEditors?: string[];
	addedEditors?: WireTextEditorAddData[];
	hasNewActiveEditor?: boolean;
	newActiveEditor?: string | null;
}

interface SyncEditorPropertiesParams {
	editorId: string;
	selections?: ISelection[] | null;
	selectionSource?: string | null;
	visibleRanges?: IRange[] | null;
	options?: WireEditorOptions | null;
}

interface SyncEditorPositionsParams {
	positions: Record<string, number>;
}

interface SyncedDocumentRecord {
	uri: URI;
	uriString: string;
	versionId: number;
	isDirty: boolean;
}

interface SyncedEditorRecord {
	id: string;
	documentUri: string;
	viewColumn?: number;
}

interface ActiveQuickPickRecord {
	instance: number;
	canPickMany: boolean;
	validHandles: Set<number>;
	itemsReceived: boolean;
	cancel: () => void;
}

interface ActiveInputBoxRecord {
	instance: number;
	hasValidator: boolean;
	password: boolean;
	cancel: () => void;
}

interface WireQuickInputButton {
	handle: number;
	tooltip: string | null;
	iconId: string | null;
	iconLightPath: string | null;
	iconDarkPath: string | null;
	location: number | null;
	toggleChecked: boolean | null;
}

interface WireQuickPickItem {
	handle: number | null;
	label: string;
	isSeparator: boolean;
	description: string | null;
	detail: string | null;
	picked: boolean;
	alwaysShow: boolean;
	resourceUri: string | null;
	buttons: WireQuickInputButton[] | null;
}

interface MergedQuickInputState {
	sessionId: number;
	kind: 'quickPick' | 'inputBox';
	updateSequence: number;
	visible: boolean;
	enabled: boolean;
	busy: boolean;
	ignoreFocusOut: boolean;
	title: string | null;
	step: number | null;
	totalSteps: number | null;
	value: string | null;
	valueSelectionStart: number | null;
	valueSelectionEnd: number | null;
	placeholder: string | null;
	prompt: string | null;
	password: boolean;
	validationMessage: string | null;
	validationSeverity: number;
	canSelectMany: boolean;
	matchOnDescription: boolean;
	matchOnDetail: boolean;
	sortByLabel: boolean;
	keepScrollPosition: boolean;
	buttons: WireQuickInputButton[];
	items: WireQuickPickItem[];
	activeItemHandles: number[];
	selectedItemHandles: number[];
}

interface ActiveQuickInputRecord {
	sessionId: number;
	state: MergedQuickInputState;
	validItemHandles: Set<number>;
	validButtonHandles: Set<number>;
	validItemButtonHandles: Map<number, Set<number>>;
}

interface WireStatusBarEntry {
	entryId: string;
	id: string;
	name: string;
	text: string;
	tooltip: string | null;
	alignment: number; // 0 = Left, 1 = Right
	priority: number | null;
	commandId: string | null;
	commandArgumentsJson: string | null;
	color: string | null;
	backgroundColor: string | null;
	extensionId: string | null;
}

interface WireTreeViewRegistration {
	treeViewId: string;
	showCollapseAll: boolean;
	canSelectMany: boolean;
	title: string | null;
	description: string | null;
	message: string | null;
	badgeValue: number | null;
	badgeTooltip: string | null;
}

interface WireTreeItem {
	handle: string;
	parentHandle: string | null;
	label: string;
	description: string | null;
	tooltip: string | null;
	collapsibleState: number;
	contextValue: string | null;
	iconId: string | null;
	commandId: string | null;
	commandTitle: string | null;
	commandArgumentsJson: string | null;
	resourceUri: string | null;
}

interface WireProgressUpdate {
	handle: number;
	title: string | null;
	message: string | null;
	increment: number | null;
	location: string | null;
	cancellable: boolean;
	completed: boolean;
}

interface OutputChannelRecord {
	channelId: string;
	label: string;
	fileKey: string;
	isLogChannel: boolean;
	chunks: Buffer[];
	baseByteOffset: number;
	totalBytes: number;
}

class BridgeCodedError extends Error {
	constructor(
		public readonly code: string,
		message: string
	) {
		super(message);
		this.name = 'BridgeCodedError';
	}
}

class HostCallbackError extends Error {
	constructor(
		public readonly code: string,
		message: string
	) {
		super(message);
		this.name = 'HostCallbackError';
	}
}

function writeWireMessage(msg: OutboundResponse | OutboundCallback | OutboundEvent): void {
	process.stdout.write(JSON.stringify(msg) + '\n');
}

function emptyConfigModel(): IConfigurationModel {
	return { contents: {}, keys: [], overrides: [] };
}

const PROTECTED_CONFIG_PREFIXES = ['http'] as const;
const FORBIDDEN_PATH_SEGMENTS = new Set(['__proto__', 'constructor', 'prototype']);

function sanitizeConfigValue(value: unknown): unknown {
	if (value === null || typeof value !== 'object') {
		return value;
	}
	if (Array.isArray(value)) {
		return value.map(sanitizeConfigValue);
	}
	const out: Record<string, unknown> = Object.create(null);
	for (const [k, v] of Object.entries(value as Record<string, unknown>)) {
		if (FORBIDDEN_PATH_SEGMENTS.has(k)) {
			continue;
		}
		out[k] = sanitizeConfigValue(v);
	}
	return out;
}

function isProtectedConfigKey(key: string): boolean {
	for (const prefix of PROTECTED_CONFIG_PREFIXES) {
		if (key === prefix || key.startsWith(`${prefix}.`)) {
			return true;
		}
	}
	return false;
}

function tryInsertDotPath(root: Record<string, unknown>, key: string, value: unknown): boolean {
	if (!key || isProtectedConfigKey(key)) {
		return false;
	}
	const segments = key.split('.');
	if (segments.some(seg => seg.length === 0 || FORBIDDEN_PATH_SEGMENTS.has(seg))) {
		return false;
	}

	const last = segments.pop()!;
	let curr: Record<string, unknown> = root;
	for (const seg of segments) {
		const existing = Object.prototype.hasOwnProperty.call(curr, seg) ? curr[seg] : undefined;
		if (existing === undefined) {
			const next: Record<string, unknown> = Object.create(null);
			curr[seg] = next;
			curr = next;
		} else if (existing !== null && typeof existing === 'object' && !Array.isArray(existing)) {
			curr = existing as Record<string, unknown>;
		} else {
			// Conflict with an existing scalar/null/array node; skip cleanly.
			return false;
		}
	}

	const existingLeaf = Object.prototype.hasOwnProperty.call(curr, last) ? curr[last] : undefined;
	if (existingLeaf !== undefined && existingLeaf !== null && typeof existingLeaf === 'object' && !Array.isArray(existingLeaf) && Object.keys(existingLeaf).length > 0) {
		// Do not clobber an existing nested subtree with a leaf default.
		return false;
	}

	curr[last] = sanitizeConfigValue(value);
	return true;
}

function parseExtensionConfigScope(rawScope: unknown): number {
	if (typeof rawScope === 'number' && Number.isInteger(rawScope) && rawScope >= 1 && rawScope <= 7) {
		return rawScope;
	}
	if (typeof rawScope === 'string') {
		switch (rawScope.toLowerCase()) {
			case 'application':
				return 1;
			case 'machine':
				return 2;
			case 'application-machine':
				return 3;
			case 'window':
				return 4;
			case 'resource':
				return 5;
			case 'language-overridable':
				return 6;
			case 'machine-overridable':
				return 7;
		}
	}
	return 4; // ConfigurationScope.WINDOW default in upstream configurationRegistry.ts
}

const OVERRIDE_IDENTIFIER_PATTERN = `\\[([^\\]]+)\\]`;
const OVERRIDE_PROPERTY_REGEX = new RegExp(`^(${OVERRIDE_IDENTIFIER_PATTERN})+$`);

function parseOverrideIdentifiers(key: string): string[] {
	if (!OVERRIDE_PROPERTY_REGEX.test(key)) {
		return [];
	}
	const identifiers: string[] = [];
	const seen = new Set<string>();
	const regex = new RegExp(OVERRIDE_IDENTIFIER_PATTERN, 'g');
	let match: RegExpExecArray | null;
	while ((match = regex.exec(key)) !== null) {
		const id = match[1].trim();
		if (id.length > 0 && !seen.has(id)) {
			seen.add(id);
			identifiers.push(id);
		}
	}
	return identifiers;
}

function isValidConfigDotKey(key: string): boolean {
	if (!key || isProtectedConfigKey(key)) {
		return false;
	}
	const segments = key.split('.');
	return !segments.some(seg => seg.length === 0 || FORBIDDEN_PATH_SEGMENTS.has(seg));
}

interface ConfigOverrideBucket {
	identifiers: string[];
	bracketKey: string;
	values: Map<string, unknown>;
}

interface ConfigModelAccumulator {
	values: Map<string, unknown>;
	overrides: Map<string, ConfigOverrideBucket>;
}

interface ExtensionDefaultConfigurationParts {
	propertyDefaults: ConfigModelAccumulator;
	configurationDefaults: ConfigModelAccumulator;
	scopes: Map<string, number>;
}

function createConfigModelAccumulator(): ConfigModelAccumulator {
	return {
		values: new Map<string, unknown>(),
		overrides: new Map<string, ConfigOverrideBucket>(),
	};
}

function addAccumulatorValue(acc: ConfigModelAccumulator, key: string, value: unknown): boolean {
	if (value === undefined || !isValidConfigDotKey(key)) {
		return false;
	}
	acc.values.set(key, sanitizeConfigValue(value));
	return true;
}

function addAccumulatorOverrideValue(
	acc: ConfigModelAccumulator,
	rawIdentifiers: ReadonlyArray<string>,
	key: string,
	value: unknown
): boolean {
	if (value === undefined || !isValidConfigDotKey(key)) {
		return false;
	}
	const identifiers: string[] = [];
	const seen = new Set<string>();
	for (const rawId of rawIdentifiers) {
		if (typeof rawId !== 'string') {
			continue;
		}
		const trimmed = rawId.trim();
		if (trimmed.length > 0 && !seen.has(trimmed)) {
			seen.add(trimmed);
			identifiers.push(trimmed);
		}
	}
	if (identifiers.length === 0) {
		return false;
	}
	const bracketKey = identifiers.map(id => `[${id}]`).join('');
	let bucket = acc.overrides.get(bracketKey);
	if (!bucket) {
		bucket = {
			identifiers,
			bracketKey,
			values: new Map<string, unknown>(),
		};
		acc.overrides.set(bracketKey, bucket);
	}
	bucket.values.set(key, sanitizeConfigValue(value));
	return true;
}

function mergeAccumulatorInto(target: ConfigModelAccumulator, source: ConfigModelAccumulator): void {
	for (const [k, v] of source.values.entries()) {
		target.values.set(k, sanitizeConfigValue(v));
	}
	for (const bucket of source.overrides.values()) {
		for (const [k, v] of bucket.values.entries()) {
			addAccumulatorOverrideValue(target, bucket.identifiers, k, v);
		}
	}
}

function mergeWireConfigModelInto(
	target: ConfigModelAccumulator,
	raw: WireConfigurationModelData | null | undefined
): void {
	if (!raw || typeof raw !== 'object') {
		return;
	}
	if (raw.values && typeof raw.values === 'object' && !Array.isArray(raw.values)) {
		for (const [k, v] of Object.entries(raw.values)) {
			addAccumulatorValue(target, k, v);
		}
	}
	if (Array.isArray(raw.overrides)) {
		for (const ov of raw.overrides) {
			if (!ov || !Array.isArray(ov.identifiers) || !ov.values || typeof ov.values !== 'object') {
				continue;
			}
			for (const [k, v] of Object.entries(ov.values)) {
				addAccumulatorOverrideValue(target, ov.identifiers, k, v);
			}
		}
	}
}

function materializeConfigModel(
	acc: ConfigModelAccumulator,
	includeProtectedHttpDefaults = false
): IConfigurationModel {
	const contents: Record<string, unknown> = Object.create(null);
	const keySet = new Set<string>();
	const overrides: IOverrides[] = [];

	if (includeProtectedHttpDefaults) {
		const httpDefaults: Record<string, unknown> = Object.create(null);
		httpDefaults.proxySupport = 'off';
		httpDefaults.systemCertificates = false;
		httpDefaults.systemCertificatesNode = false;
		httpDefaults.fetchAdditionalSupport = false;
		httpDefaults.webSocketAdditionalSupport = false;
		contents.http = httpDefaults;
		keySet.add('http.proxySupport');
		keySet.add('http.systemCertificates');
		keySet.add('http.systemCertificatesNode');
		keySet.add('http.fetchAdditionalSupport');
		keySet.add('http.webSocketAdditionalSupport');
	}

	for (const [k, v] of acc.values.entries()) {
		if (tryInsertDotPath(contents, k, v)) {
			keySet.add(k);
		}
	}

	for (const bucket of acc.overrides.values()) {
		const ovContents: Record<string, unknown> = Object.create(null);
		const ovFlat: Record<string, unknown> = Object.create(null);
		const ovKeys: string[] = [];
		for (const [k, v] of bucket.values.entries()) {
			if (tryInsertDotPath(ovContents, k, v)) {
				ovKeys.push(k);
				ovFlat[k] = sanitizeConfigValue(v);
			}
		}
		if (ovKeys.length === 0) {
			continue;
		}
		overrides.push({
			identifiers: [...bucket.identifiers],
			keys: ovKeys,
			contents: ovContents,
		});
		contents[bucket.bracketKey] = ovFlat;
		keySet.add(bucket.bracketKey);
	}

	return {
		contents,
		keys: [...keySet],
		overrides,
	};
}

function buildDefaultConfiguration(extensions: ReadonlyArray<IExtensionDescription>): ExtensionDefaultConfigurationParts {
	const propertyDefaults = createConfigModelAccumulator();
	const configurationDefaults = createConfigModelAccumulator();
	const scopes = new Map<string, number>();

	for (const ext of extensions) {
		const contributes = ext.contributes as Record<string, unknown> | undefined;
		if (!contributes || typeof contributes !== 'object') {
			continue;
		}

		// 1. contributes.configuration (object or array; sections without properties are tolerated)
		const rawConfig = contributes.configuration;
		if (rawConfig) {
			const sections = Array.isArray(rawConfig) ? rawConfig : [rawConfig];
			for (const section of sections) {
				if (!section || typeof section !== 'object' || Array.isArray(section)) {
					continue;
				}
				const props = (section as Record<string, unknown>).properties;
				if (!props || typeof props !== 'object' || Array.isArray(props)) {
					continue;
				}
				for (const [propKey, propSchema] of Object.entries(props as Record<string, unknown>)) {
					if (!propSchema || typeof propSchema !== 'object' || Array.isArray(propSchema)) {
						continue;
					}
					const schemaObj = propSchema as Record<string, unknown>;
					if (!isProtectedConfigKey(propKey)) {
						scopes.set(propKey, parseExtensionConfigScope(schemaObj.scope));
					}
					if (!Object.prototype.hasOwnProperty.call(schemaObj, 'default')) {
						continue;
					}
					addAccumulatorValue(propertyDefaults, propKey, schemaObj.default);
				}
			}
		}

		// 2. contributes.configurationDefaults (both [language] overrides and top-level defaults;
		//    parsed independently of contributes.configuration / properties)
		const rawConfigDefaults = contributes.configurationDefaults;
		if (rawConfigDefaults && typeof rawConfigDefaults === 'object' && !Array.isArray(rawConfigDefaults)) {
			for (const [rawKey, rawVal] of Object.entries(rawConfigDefaults as Record<string, unknown>)) {
				if (rawVal === undefined) {
					continue;
				}
				if (OVERRIDE_PROPERTY_REGEX.test(rawKey)) {
					const identifiers = parseOverrideIdentifiers(rawKey);
					if (identifiers.length === 0 || !rawVal || typeof rawVal !== 'object' || Array.isArray(rawVal)) {
						continue;
					}
					for (const [innerKey, innerVal] of Object.entries(rawVal as Record<string, unknown>)) {
						addAccumulatorOverrideValue(configurationDefaults, identifiers, innerKey, innerVal);
					}
				} else {
					addAccumulatorValue(configurationDefaults, rawKey, rawVal);
				}
			}
		}
	}

	return {
		propertyDefaults,
		configurationDefaults,
		scopes,
	};
}

function buildWireConfigModel(raw: WireConfigurationModelData | null | undefined): IConfigurationModel {
	if (!raw || typeof raw !== 'object') {
		return emptyConfigModel();
	}
	const acc = createConfigModelAccumulator();
	mergeWireConfigModelInto(acc, raw);
	return materializeConfigModel(acc, false);
}

function buildLayeredConfigurationInitData(
	extensionDefaults: ExtensionDefaultConfigurationParts,
	snapshot: WireConfigurationSnapshot | null | undefined
): IConfigurationInitData {
	const mergedScopes = new Map<string, number>(extensionDefaults.scopes);
	if (snapshot?.scopes && typeof snapshot.scopes === 'object') {
		for (const [k, v] of Object.entries(snapshot.scopes)) {
			if (!isProtectedConfigKey(k) && typeof v === 'number' && Number.isInteger(v) && v >= 1 && v <= 7) {
				mergedScopes.set(k, v);
			}
		}
	}

	// Build defaults layer strictly inside `defaults` (never leaking into userLocal/workspace/folders).
	// Precedence: extension configuration.properties defaults -> Core-built defaults (built-ins + Core schema + Core language defaults)
	// -> extension configurationDefaults ([lang] & non-lang default overrides), with protected http.* enforced immutably.
	const mergedDefaults = createConfigModelAccumulator();
	mergeAccumulatorInto(mergedDefaults, extensionDefaults.propertyDefaults);
	mergeWireConfigModelInto(mergedDefaults, snapshot?.defaults);
	mergeAccumulatorInto(mergedDefaults, extensionDefaults.configurationDefaults);
	const defaults = materializeConfigModel(mergedDefaults, true);

	const folders: [URI, IConfigurationModel][] = [];
	if (Array.isArray(snapshot?.folders)) {
		for (const f of snapshot.folders) {
			if (!f || typeof f.folderUri !== 'string' || f.folderUri.trim().length === 0) {
				continue;
			}
			folders.push([URI.parse(f.folderUri), buildWireConfigModel(f.model)]);
		}
	}

	return {
		defaults,
		policy: buildWireConfigModel(snapshot?.policy),
		application: buildWireConfigModel(snapshot?.application),
		userLocal: buildWireConfigModel(snapshot?.userLocal),
		userRemote: emptyConfigModel(),
		workspace: buildWireConfigModel(snapshot?.workspace),
		folders,
		configurationScopes: [...mergedScopes.entries()],
	};
}

function lookupDotPath(root: Record<string, unknown> | undefined, key: string): unknown {
	if (!root) {
		return undefined;
	}
	if (Object.prototype.hasOwnProperty.call(root, key)) {
		return root[key];
	}
	const parts = key.split('.');
	let curr: unknown = root;
	for (const part of parts) {
		if (curr === null || typeof curr !== 'object' || Array.isArray(curr)) {
			return undefined;
		}
		if (!Object.prototype.hasOwnProperty.call(curr, part)) {
			return undefined;
		}
		curr = (curr as Record<string, unknown>)[part];
	}
	return curr;
}

function deepJsonEqual(a: unknown, b: unknown): boolean {
	if (a === b) {
		return true;
	}
	if (a === null || b === null || typeof a !== typeof b) {
		return false;
	}
	if (Array.isArray(a) || Array.isArray(b)) {
		if (!Array.isArray(a) || !Array.isArray(b) || a.length !== b.length) {
			return false;
		}
		for (let i = 0; i < a.length; i++) {
			if (!deepJsonEqual(a[i], b[i])) {
				return false;
			}
		}
		return true;
	}
	if (typeof a === 'object') {
		const aObj = a as Record<string, unknown>;
		const bObj = b as Record<string, unknown>;
		const aKeys = Object.keys(aObj);
		const bKeys = Object.keys(bObj);
		if (aKeys.length !== bKeys.length) {
			return false;
		}
		for (const k of aKeys) {
			if (!Object.prototype.hasOwnProperty.call(bObj, k) || !deepJsonEqual(aObj[k], bObj[k])) {
				return false;
			}
		}
		return true;
	}
	return false;
}

function diffConfigModels(
	prev: IConfigurationModel,
	next: IConfigurationModel,
	affectedKeys: Set<string>,
	affectedOverrides: Map<string, Set<string>>
): void {
	const allKeys = new Set<string>([...prev.keys, ...next.keys]);
	for (const key of allKeys) {
		if (key.startsWith('[') && key.endsWith(']')) {
			continue;
		}
		const prevVal = lookupDotPath(prev.contents as Record<string, unknown>, key);
		const nextVal = lookupDotPath(next.contents as Record<string, unknown>, key);
		if (!deepJsonEqual(prevVal, nextVal)) {
			affectedKeys.add(key);
		}
	}

	const prevByLang = new Map<string, Map<string, unknown>>();
	for (const ov of prev.overrides) {
		for (const lang of ov.identifiers) {
			let map = prevByLang.get(lang);
			if (!map) {
				map = new Map<string, unknown>();
				prevByLang.set(lang, map);
			}
			for (const k of ov.keys) {
				map.set(k, lookupDotPath(ov.contents as Record<string, unknown>, k));
			}
		}
	}

	const nextByLang = new Map<string, Map<string, unknown>>();
	for (const ov of next.overrides) {
		for (const lang of ov.identifiers) {
			let map = nextByLang.get(lang);
			if (!map) {
				map = new Map<string, unknown>();
				nextByLang.set(lang, map);
			}
			for (const k of ov.keys) {
				map.set(k, lookupDotPath(ov.contents as Record<string, unknown>, k));
			}
		}
	}

	const allLangs = new Set<string>([...prevByLang.keys(), ...nextByLang.keys()]);
	for (const lang of allLangs) {
		const pMap = prevByLang.get(lang) ?? new Map<string, unknown>();
		const nMap = nextByLang.get(lang) ?? new Map<string, unknown>();
		const langKeys = new Set<string>([...pMap.keys(), ...nMap.keys()]);
		for (const k of langKeys) {
			const pv = pMap.has(k) ? pMap.get(k) : undefined;
			const nv = nMap.has(k) ? nMap.get(k) : undefined;
			if (!deepJsonEqual(pv, nv)) {
				let set = affectedOverrides.get(lang);
				if (!set) {
					set = new Set<string>();
					affectedOverrides.set(lang, set);
				}
				set.add(k);
				affectedKeys.add(`[${lang}]`);
			}
		}
	}
}

function computeConfigurationDiff(
	prev: IConfigurationInitData,
	next: IConfigurationInitData
): IConfigurationChange {
	const affectedKeys = new Set<string>();
	const affectedOverrides = new Map<string, Set<string>>();

	diffConfigModels(prev.defaults, next.defaults, affectedKeys, affectedOverrides);
	diffConfigModels(prev.policy, next.policy, affectedKeys, affectedOverrides);
	diffConfigModels(prev.application, next.application, affectedKeys, affectedOverrides);
	diffConfigModels(prev.userLocal, next.userLocal, affectedKeys, affectedOverrides);
	diffConfigModels(prev.userRemote, next.userRemote, affectedKeys, affectedOverrides);
	diffConfigModels(prev.workspace, next.workspace, affectedKeys, affectedOverrides);

	const prevFolders = new Map<string, IConfigurationModel>();
	for (const [uri, model] of prev.folders) {
		prevFolders.set(URI.revive(uri).toString(), model);
	}
	const nextFolders = new Map<string, IConfigurationModel>();
	for (const [uri, model] of next.folders) {
		nextFolders.set(URI.revive(uri).toString(), model);
	}

	const allFolderKeys = new Set<string>([...prevFolders.keys(), ...nextFolders.keys()]);
	for (const folderKey of allFolderKeys) {
		diffConfigModels(
			prevFolders.get(folderKey) ?? emptyConfigModel(),
			nextFolders.get(folderKey) ?? emptyConfigModel(),
			affectedKeys,
			affectedOverrides
		);
	}

	return {
		keys: [...affectedKeys],
		overrides: [...affectedOverrides.entries()].map(([lang, keys]) => [lang, [...keys]]),
	};
}

function normalizeQuickInputButton(raw: TransferQuickInputButton): WireQuickInputButton {
	let iconId: string | null = null;
	let iconLightPath: string | null = null;
	let iconDarkPath: string | null = null;

	const dto = raw.iconPathDto as Record<string, unknown> | undefined;
	if (dto && typeof dto === 'object') {
		if (typeof dto.id === 'string') {
			iconId = dto.id;
		} else if ('light' in dto || 'dark' in dto) {
			if (dto.light && typeof dto.light === 'object') {
				iconLightPath = URI.revive(dto.light as UriComponents).toString();
			}
			if (dto.dark && typeof dto.dark === 'object') {
				iconDarkPath = URI.revive(dto.dark as UriComponents).toString();
			}
		} else if (typeof dto.scheme === 'string' || typeof dto.path === 'string') {
			const uriStr = URI.revive(dto as unknown as UriComponents).toString();
			iconLightPath = uriStr;
			iconDarkPath = uriStr;
		}
	}

	return {
		handle: raw.handle,
		tooltip: typeof raw.tooltip === 'string' ? raw.tooltip : null,
		iconId,
		iconLightPath,
		iconDarkPath,
		location: typeof raw.location === 'number' ? raw.location : null,
		toggleChecked: raw.toggle && typeof raw.toggle.checked === 'boolean' ? raw.toggle.checked : null,
	};
}

function normalizeQuickPickItems(
	items: TransferQuickPickItemOrSeparator[] | undefined,
	validItemHandles: Set<number>,
	validItemButtonHandles?: Map<number, Set<number>>
): WireQuickPickItem[] {
	validItemHandles.clear();
	validItemButtonHandles?.clear();

	return (items ?? []).map(raw => {
		if ((raw as { type?: string }).type === 'separator') {
			return {
				handle: null,
				label: raw.label ?? '',
				isSeparator: true,
				description: null,
				detail: null,
				picked: false,
				alwaysShow: false,
				resourceUri: null,
				buttons: null,
			};
		}
		const pick = raw as TransferQuickPickItem;
		let buttons: WireQuickInputButton[] | null = null;
		if (Array.isArray(pick.buttons) && pick.buttons.length > 0) {
			buttons = pick.buttons.map(normalizeQuickInputButton);
			if (typeof pick.handle === 'number' && validItemButtonHandles) {
				validItemButtonHandles.set(pick.handle, new Set(buttons.map(b => b.handle)));
			}
		}
		if (typeof pick.handle === 'number') {
			validItemHandles.add(pick.handle);
		}
		return {
			handle: pick.handle,
			label: pick.label ?? '',
			isSeparator: false,
			description: pick.description ?? null,
			detail: pick.detail ?? null,
			picked: Boolean(pick.picked),
			alwaysShow: Boolean(pick.alwaysShow),
			resourceUri: pick.resourceUri ? URI.revive(pick.resourceUri).toString() : null,
			buttons,
		};
	});
}

function normalizeValidationMessage(raw: unknown): { message: string | null; severity: number } {
	if (raw === null || raw === undefined || raw === '') {
		return { message: null, severity: 0 };
	}
	if (typeof raw === 'string') {
		return { message: raw, severity: 3 }; // Severity.Error
	}
	if (typeof raw === 'object') {
		const obj = raw as { content?: unknown; message?: unknown; severity?: unknown };
		const text = typeof obj.content === 'string'
			? obj.content
			: typeof obj.message === 'string'
				? obj.message
				: null;
		if (!text) {
			return { message: null, severity: 0 };
		}
		const sev = typeof obj.severity === 'number' && Number.isInteger(obj.severity) ? obj.severity : 3;
		return { message: text, severity: sev };
	}
	return { message: String(raw), severity: 3 };
}

function extractMarkdownOrString(value: unknown): string | null {
	if (typeof value === 'string') {
		return value;
	}
	if (value && typeof value === 'object') {
		const md = value as { value?: unknown };
		if (typeof md.value === 'string') {
			return md.value;
		}
	}
	return null;
}

function extractThemeOrColorString(value: unknown): string | null {
	if (typeof value === 'string') {
		return value.length > 0 ? value : null;
	}
	if (value && typeof value === 'object') {
		const tc = value as { id?: unknown };
		if (typeof tc.id === 'string' && tc.id.length > 0) {
			return tc.id;
		}
	}
	return null;
}

function extractCommandWire(command: unknown): {
	commandId: string | null;
	commandTitle: string | null;
	commandArgumentsJson: string | null;
} {
	if (typeof command === 'string') {
		return {
			commandId: command.length > 0 ? command : null,
			commandTitle: null,
			commandArgumentsJson: null,
		};
	}
	if (!command || typeof command !== 'object') {
		return { commandId: null, commandTitle: null, commandArgumentsJson: null };
	}
	const c = command as { id?: unknown; originalId?: unknown; title?: unknown; arguments?: unknown };
	const commandId = typeof c.id === 'string' && c.id.length > 0
		? c.id
		: typeof c.originalId === 'string' && c.originalId.length > 0
			? c.originalId
			: null;
	const commandTitle = typeof c.title === 'string' && c.title.length > 0 ? c.title : null;
	let commandArgumentsJson: string | null = null;
	if (Array.isArray(c.arguments) && c.arguments.length > 0) {
		try {
			commandArgumentsJson = JSON.stringify(c.arguments);
		} catch {
			commandArgumentsJson = null;
		}
	}
	return { commandId, commandTitle, commandArgumentsJson };
}

function normalizeProgressLocation(location: unknown): string | null {
	if (typeof location === 'string') {
		return location.length > 0 ? location : null;
	}
	if (typeof location === 'number') {
		switch (location) {
			case 1:
				return 'explorer';
			case 3:
				return 'scm';
			case 5:
				return 'extensions';
			case 10:
				return 'window';
			case 15:
				return 'notification';
			case 20:
				return 'dialog';
			default:
				return String(location);
		}
	}
	return null;
}

function normalizeTreeItem(raw: ITreeItem): WireTreeItem {
	const rawLabel = raw.label as unknown;
	let label = '';
	if (typeof rawLabel === 'string') {
		label = rawLabel;
	} else if (rawLabel && typeof rawLabel === 'object') {
		const lblObj = rawLabel as { label?: unknown };
		label = extractMarkdownOrString(lblObj.label) ?? '';
	}

	const resourceUri = raw.resourceUri ? URI.revive(raw.resourceUri).toString() : null;
	if (!label && resourceUri) {
		const pathPart = URI.revive(raw.resourceUri!).path;
		const slash = pathPart.lastIndexOf('/');
		label = slash >= 0 ? pathPart.slice(slash + 1) : pathPart;
	}

	let description: string | null = null;
	if (typeof raw.description === 'string') {
		description = raw.description;
	} else if (raw.description === true && raw.resourceUri) {
		const pathPart = URI.revive(raw.resourceUri).path;
		const slash = pathPart.lastIndexOf('/');
		description = slash > 0 ? pathPart.slice(0, slash) : null;
	}

	const tooltip = extractMarkdownOrString(raw.tooltip);
	const collapsibleState = typeof raw.collapsibleState === 'number' && Number.isInteger(raw.collapsibleState)
		? raw.collapsibleState
		: 0;
	const contextValue = typeof raw.contextValue === 'string' && raw.contextValue.length > 0 ? raw.contextValue : null;

	let iconId: string | null = null;
	if (raw.themeIcon && typeof raw.themeIcon === 'object' && typeof raw.themeIcon.id === 'string' && raw.themeIcon.id.length > 0) {
		iconId = raw.themeIcon.id;
	}

	const cmd = extractCommandWire(raw.command);

	return {
		handle: typeof raw.handle === 'string' ? raw.handle : '',
		parentHandle: typeof raw.parentHandle === 'string' ? raw.parentHandle : null,
		label,
		description,
		tooltip,
		collapsibleState,
		contextValue,
		iconId,
		commandId: cmd.commandId,
		commandTitle: cmd.commandTitle,
		commandArgumentsJson: cmd.commandArgumentsJson,
		resourceUri,
	};
}

function resolveEditorOptions(options?: WireEditorOptions | null): IResolvedTextEditorConfiguration {
	const tabSize = typeof options?.tabSize === 'number' && options.tabSize > 0 ? options.tabSize : 4;
	const indentSize = typeof options?.indentSize === 'number' && options.indentSize > 0 ? options.indentSize : tabSize;
	return {
		tabSize,
		indentSize,
		originalIndentSize: indentSize === tabSize ? 'tabSize' : indentSize,
		insertSpaces: typeof options?.insertSpaces === 'boolean' ? options.insertSpaces : true,
		cursorStyle: typeof options?.cursorStyle === 'number' ? options.cursorStyle : DEFAULT_CURSOR_STYLE_LINE,
		lineNumbers: typeof options?.lineNumbers === 'number' ? options.lineNumbers : DEFAULT_LINE_NUMBERS_ON,
	};
}

function viewColumnToEditorGroupColumn(viewColumn: number | null | undefined): number | undefined {
	if (viewColumn === null || viewColumn === undefined) {
		return undefined;
	}
	if (!Number.isInteger(viewColumn) || viewColumn < 1) {
		throw new BridgeCodedError(
			'INVALID_VIEW_COLUMN',
			`Published editor viewColumn must be a positive 1-based integer (ViewColumn.One = 1), got ${viewColumn}.`
		);
	}
	return viewColumn - 1;
}

function editorGroupColumnToViewColumn(position: number | undefined): number | null {
	if (typeof position !== 'number') {
		return null;
	}
	if (position >= 0) {
		return position + 1;
	}
	// Preserve ACTIVE_GROUP (-1) and SIDE_GROUP (-2)
	return position;
}

function mapUpstreamEol(eol: number | undefined): 'lf' | 'crlf' | null {
	if (eol === UPSTREAM_EOL_LF) {
		return 'lf';
	}
	if (eol === UPSTREAM_EOL_CRLF) {
		return 'crlf';
	}
	return null;
}

function loadExtensionDescription(
	extDir: string,
	isUnderDevelopment: boolean
): {
	description: IExtensionDescription;
	implicitActivationEvents: string[];
} {
	const resolvedDir = resolve(extDir);
	const manifestPath = join(resolvedDir, 'package.json');
	const raw = JSON.parse(readFileSync(manifestPath, 'utf8'));
	if (!raw.publisher || !raw.name || !raw.version) {
		throw new Error(`Invalid extension manifest at ${manifestPath}: missing publisher, name, or version`);
	}

	const id = `${raw.publisher}.${raw.name}`;
	const identifier = new ExtensionIdentifier(id);

	const activationEvents: string[] = Array.isArray(raw.activationEvents) ? [...raw.activationEvents] : [];
	if (raw.contributes?.commands) {
		const commands = Array.isArray(raw.contributes.commands)
			? raw.contributes.commands
			: [raw.contributes.commands];
		for (const cmd of commands) {
			if (cmd && typeof cmd.command === 'string') {
				const evt = `onCommand:${cmd.command}`;
				if (!activationEvents.includes(evt)) {
					activationEvents.push(evt);
				}
			}
		}
	}
	if (raw.contributes?.views && typeof raw.contributes.views === 'object' && !Array.isArray(raw.contributes.views)) {
		for (const locationViews of Object.values(raw.contributes.views as Record<string, unknown>)) {
			if (!Array.isArray(locationViews)) continue;
			for (const view of locationViews) {
				if (view && typeof view === 'object' && typeof (view as { id?: unknown }).id === 'string') {
					const evt = `onView:${(view as { id: string }).id}`;
					if (!activationEvents.includes(evt)) {
						activationEvents.push(evt);
					}
				}
			}
		}
	}

	const description: IExtensionDescription = {
		...raw,
		id,
		identifier,
		isBuiltin: false,
		isUserBuiltin: false,
		isUnderDevelopment,
		targetPlatform: TargetPlatform.UNDEFINED,
		preRelease: false,
		extensionLocation: URI.file(resolvedDir),
	};

	return { description, implicitActivationEvents: activationEvents };
}

class CodeOssHostSession {
	private server: net.Server | null = null;
	private child: ChildProcess | null = null;
	private persistentProtocol: PersistentProtocol | null = null;
	private rpc: RPCProtocol | null = null;
	private ownedTempDir: string | null = null;
	private socketPath: string | null = null;

	private generation = 1;
	private callbackTimeoutMs = 30000;
	private nextCallbackId = 1;
	private readonly pendingCallbacks = new Map<
		number,
		{
			resolve: (value: unknown) => void;
			reject: (reason: Error) => void;
			timer: NodeJS.Timeout | null;
		}
	>();
	private readonly activeQuickPicks = new Map<number, ActiveQuickPickRecord>();
	private readonly activeInputBoxes = new Map<number, ActiveInputBoxRecord>();
	private nextInputBoxInstance = 1;
	private readonly activeQuickInputs = new Map<number, ActiveQuickInputRecord>();
	private readonly statusBarEntries = new Map<string, WireStatusBarEntry>();
	private readonly registeredTreeViews = new Map<string, WireTreeViewRegistration>();
	private readonly activeProgress = new Map<number, WireProgressUpdate>();
	private readonly outputChannelsById = new Map<string, OutputChannelRecord>();
	private readonly outputChannelsByFile = new Map<string, OutputChannelRecord>();
	private readonly outputChannelCounters = new Map<string, number>();
	private readonly cancelledRequests = new Set<number>();

	private readonly registeredCommands = new Set<string>();
	private readonly activatedExtensions = new Map<string, { activationCount: number; lastReason: unknown }>();
	private readonly activationErrors: Array<{ extensionId: string; error: unknown }> = [];
	private readonly runtimeErrors: Array<{ extensionId: string; error: unknown }> = [];
	private readonly unexpectedErrors: unknown[] = [];
	private readonly observedCalls: string[] = [];
	private readonly unsupportedCalls: string[] = [];
	private readonly rejectedWorkspaceEdits: Array<{ reason: string; detail?: unknown }> = [];
	private readonly startupRegistrations: Array<{ actor: string; method: string; detail?: unknown }> = [];
	private readonly consoleEntries: unknown[] = [];
	private readonly hostStderr: string[] = [];
	private readonly hostStdout: string[] = [];
	private readonly storageGlobal = new Map<string, Record<string, unknown>>();
	private readonly storageWorkspace = new Map<string, Record<string, unknown>>();
	private readonly syncedDocuments = new Map<string, SyncedDocumentRecord>();
	private readonly syncedEditors = new Map<string, SyncedEditorRecord>();
	private activeEditorId: string | null = null;
	private readonly extensionDescriptions = new Map<string, IExtensionDescription>();
	private extensionDefaultConfig: ExtensionDefaultConfigurationParts = {
		propertyDefaults: createConfigModelAccumulator(),
		configurationDefaults: createConfigModelAccumulator(),
		scopes: new Map<string, number>(),
	};
	private currentConfigInitData: IConfigurationInitData | null = null;
	private configurationDefaultKeys: string[] = [];
	private storageFilePath: string | null = null;
	private performanceMarksReceived = false;
	private exitPromise: Promise<{ code: number | null; signal: NodeJS.Signals | null }> | null = null;
	private isShuttingDown = false;
	private initialized = false;
	private disconnected = false;
	private commit = '';
	private version = '';

	get currentGeneration(): number {
		return this.generation;
	}

	get isInitialized(): boolean {
		return this.initialized;
	}

	private recordCall(actor: string, method: string): void {
		this.observedCalls.push(`${actor}.${method}`);
	}

	private emitEvent(event: string, params: Record<string, unknown>): void {
		writeWireMessage({
			kind: 'event',
			generation: this.generation,
			event,
			params,
		});
	}

	private invokeHostCallback<T = Record<string, unknown>>(
		method: string,
		params: Record<string, unknown>,
		timeoutMs: number = this.callbackTimeoutMs
	): Promise<T> {
		if (this.isShuttingDown || this.disconnected) {
			return Promise.reject(new HostCallbackError('HOST_DISCONNECTED', `Cannot invoke '${method}' after disconnect.`));
		}

		const id = this.nextCallbackId++;
		return new Promise<T>((resolveCb, rejectCb) => {
			const timer =
				timeoutMs > 0
					? setTimeout(() => {
							this.pendingCallbacks.delete(id);
							rejectCb(new HostCallbackError('CALLBACK_TIMEOUT', `Host callback '${method}' timed out after ${timeoutMs}ms.`));
						}, timeoutMs)
					: null;

			this.pendingCallbacks.set(id, {
				resolve: value => {
					if (timer) clearTimeout(timer);
					resolveCb(value as T);
				},
				reject: err => {
					if (timer) clearTimeout(timer);
					rejectCb(err);
				},
			});

			writeWireMessage({
				kind: 'callback',
				generation: this.generation,
				id,
				method,
				params,
			});
		});
	}

	handleCallbackResponse(msg: InboundCallbackResponseMessage): void {
		if (typeof msg.generation === 'number' && msg.generation !== this.generation) {
			return;
		}
		const pending = this.pendingCallbacks.get(msg.id);
		if (!pending) {
			return;
		}
		this.pendingCallbacks.delete(msg.id);
		if (msg.ok) {
			pending.resolve(msg.result);
		} else {
			pending.reject(
				new HostCallbackError(
					msg.error?.code ?? 'CALLBACK_ERROR',
					msg.error?.message ?? 'Host callback failed.'
				)
			);
		}
	}

	handleCancel(msg: InboundCancelMessage): void {
		if (typeof msg.generation === 'number' && msg.generation !== this.generation) {
			return;
		}
		this.cancelledRequests.add(msg.id);
	}

	isRequestCancelled(id: number): boolean {
		return this.cancelledRequests.has(id);
	}

	clearCancelledRequest(id: number): void {
		this.cancelledRequests.delete(id);
	}

	private failAllCallbacks(reason: string): void {
		const err = new HostCallbackError('HOST_DISCONNECTED', reason);
		for (const [id, pending] of this.pendingCallbacks.entries()) {
			if (pending.timer) clearTimeout(pending.timer);
			this.pendingCallbacks.delete(id);
			pending.reject(err);
		}
		for (const [instance, qp] of this.activeQuickPicks.entries()) {
			this.activeQuickPicks.delete(instance);
			qp.cancel();
		}
		for (const [instance, ib] of this.activeInputBoxes.entries()) {
			this.activeInputBoxes.delete(instance);
			ib.cancel();
		}
		this.activeQuickInputs.clear();
	}

	private persistStorage(): void {
		if (!this.storageFilePath) {
			return;
		}
		const payload = {
			global: Object.fromEntries(this.storageGlobal.entries()),
			workspace: Object.fromEntries(this.storageWorkspace.entries()),
		};
		writeFileSync(this.storageFilePath, JSON.stringify(payload, null, 2), 'utf8');
	}

	private createPartialActor(
		actorName: string,
		implemented: Record<string, (...args: any[]) => unknown> = {}
	): Record<string, (...args: unknown[]) => unknown> {
		return new Proxy(implemented, {
			get: (target, prop) => {
				if (typeof prop !== 'string') {
					return undefined;
				}
				if (prop === 'dispose') {
					return target.dispose ?? (() => {});
				}
				if (Object.prototype.hasOwnProperty.call(target, prop)) {
					return target[prop];
				}
				return (..._args: unknown[]) => {
					this.recordCall(actorName, prop);
					const sig = `${actorName}.${prop}`;
					this.unsupportedCalls.push(sig);
					throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
				};
			},
		});
	}

	private registerMainThreadActors(rpc: RPCProtocol): void {
		// Install strict unsupported trap on every MainContext actor first so no silent no-op exists.
		for (const [name, identifier] of Object.entries(MainContext)) {
			rpc.set(identifier as ProxyIdentifier<unknown>, this.createPartialActor(name));
		}

		// --- MainThreadExtensionService ---
		rpc.set(MainContext.MainThreadExtensionService, this.createPartialActor('MainThreadExtensionService', {
			$getExtension: async (extensionId: string) => {
				this.recordCall('MainThreadExtensionService', '$getExtension');
				return this.extensionDescriptions.get(ExtensionIdentifier.toKey(extensionId));
			},
			$activateExtension: async (extensionId: ExtensionIdentifier, reason: unknown) => {
				this.recordCall('MainThreadExtensionService', '$activateExtension');
				const key = ExtensionIdentifier.toKey(extensionId);
				if (!this.extensionDescriptions.has(key)) {
					throw new Error(`Unknown extension: ${extensionId.value}`);
				}
				const extHostExt = rpc.getProxy(ExtHostContext.ExtHostExtensionService);
				await extHostExt.$activate(extensionId, reason as never);
			},
			$onWillActivateExtension: async (_extensionId: ExtensionIdentifier) => {
				this.recordCall('MainThreadExtensionService', '$onWillActivateExtension');
			},
			$onDidActivateExtension: (
				extensionId: ExtensionIdentifier,
				_codeLoadingTime: number,
				_activateCallTime: number,
				_activateResolvedTime: number,
				activationReason: unknown
			) => {
				this.recordCall('MainThreadExtensionService', '$onDidActivateExtension');
				const key = ExtensionIdentifier.toKey(extensionId);
				const prev = this.activatedExtensions.get(key);
				const count = (prev?.activationCount ?? 0) + 1;
				this.activatedExtensions.set(key, {
					activationCount: count,
					lastReason: activationReason,
				});
				this.emitEvent('extensionActivated', { extensionId: extensionId.value, activationCount: count });
			},
			$onExtensionActivationError: async (extensionId: ExtensionIdentifier, error: unknown) => {
				this.recordCall('MainThreadExtensionService', '$onExtensionActivationError');
				this.activationErrors.push({ extensionId: extensionId.value, error });
				this.emitEvent('extensionActivationError', { extensionId: extensionId.value, error });
			},
			$onExtensionRuntimeError: (extensionId: ExtensionIdentifier, error: unknown) => {
				this.recordCall('MainThreadExtensionService', '$onExtensionRuntimeError');
				this.runtimeErrors.push({ extensionId: extensionId.value, error });
				this.emitEvent('extensionRuntimeError', { extensionId: extensionId.value, error });
			},
			$setPerformanceMarks: async () => {
				this.recordCall('MainThreadExtensionService', '$setPerformanceMarks');
				this.performanceMarksReceived = true;
			},
			$asBrowserUri: async (uri: UriComponents) => {
				this.recordCall('MainThreadExtensionService', '$asBrowserUri');
				return uri;
			},
		}) as never);

		// --- MainThreadCommands ---
		rpc.set(MainContext.MainThreadCommands, this.createPartialActor('MainThreadCommands', {
			$registerCommand: (id: string) => {
				this.recordCall('MainThreadCommands', '$registerCommand');
				const added = !this.registeredCommands.has(id);
				this.registeredCommands.add(id);
				if (added) {
					this.emitEvent('commandRegistered', { command: id });
				}
			},
			$unregisterCommand: (id: string) => {
				this.recordCall('MainThreadCommands', '$unregisterCommand');
				const removed = this.registeredCommands.delete(id);
				if (removed) {
					this.emitEvent('commandUnregistered', { command: id });
				}
			},
			$fireCommandActivationEvent: (id: string) => {
				this.recordCall('MainThreadCommands', '$fireCommandActivationEvent');
				const extHostExt = rpc.getProxy(ExtHostContext.ExtHostExtensionService);
				void extHostExt.$activateByEvent(`onCommand:${id}`, ActivationKind.Normal);
			},
			$executeCommand: async <T>(id: string, args: unknown[], retry: boolean): Promise<T | undefined> => {
				this.recordCall('MainThreadCommands', '$executeCommand');
				if (!this.registeredCommands.has(id)) {
					const extHostExt = rpc.getProxy(ExtHostContext.ExtHostExtensionService);
					await extHostExt.$activateByEvent(`onCommand:${id}`, ActivationKind.Normal);
					if (retry && this.registeredCommands.has(id)) {
						throw new Error('$executeCommand:retry');
					}
				}
				if (this.registeredCommands.has(id)) {
					const extHostCommands = rpc.getProxy(ExtHostContext.ExtHostCommands);
					return (await extHostCommands.$executeContributedCommand(id, ...args)) as T;
				}
				try {
					const res = await this.invokeHostCallback<{ handled?: boolean; result?: T; rejectionReason?: string }>(
						'executeWorkbenchCommand',
						{ command: id, args: args ?? [] }
					);
					if (res?.handled) {
						return res.result;
					}
					throw new Error(
						res?.rejectionReason || `[AwA.Code Bridge] Command '${id}' is not registered or supported.`
					);
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						throw new Error(`[AwA.Code Bridge] Command '${id}' is not registered or supported.`);
					}
					throw err;
				}
			},
			$getCommands: async () => {
				this.recordCall('MainThreadCommands', '$getCommands');
				return [...this.registeredCommands];
			},
		}) as never);

		// --- MainThreadStorage (isolated state store for workspaceState & globalState) ---
		rpc.set(MainContext.MainThreadStorage, this.createPartialActor('MainThreadStorage', {
			$initializeExtensionStorage: async (shared: boolean, key: string): Promise<string | undefined> => {
				this.recordCall('MainThreadStorage', '$initializeExtensionStorage');
				const map = shared ? this.storageGlobal : this.storageWorkspace;
				const value = map.get(key);
				return value !== undefined ? JSON.stringify(value) : undefined;
			},
			$setValue: async (shared: boolean, key: string, value: Record<string, unknown>): Promise<void> => {
				this.recordCall('MainThreadStorage', '$setValue');
				const map = shared ? this.storageGlobal : this.storageWorkspace;
				map.set(key, value);
				this.persistStorage();
			},
			$registerExtensionStorageKeysToSync: () => {
				this.recordCall('MainThreadStorage', '$registerExtensionStorageKeysToSync');
			},
		}) as never);

		// --- MainThreadWindow ---
		rpc.set(MainContext.MainThreadWindow, this.createPartialActor('MainThreadWindow', {
			$getInitialState: async () => {
				this.recordCall('MainThreadWindow', '$getInitialState');
				return { isFocused: true, isActive: true };
			},
		}) as never);

		// --- Eager Node singleton capability announcements during ExtensionHostMain startup ---
		rpc.set(MainContext.MainThreadLanguageModelTools, this.createPartialActor('MainThreadLanguageModelTools', {
			$getTools: async () => {
				this.recordCall('MainThreadLanguageModelTools', '$getTools');
				this.startupRegistrations.push({ actor: 'MainThreadLanguageModelTools', method: '$getTools' });
				return [];
			},
		}) as never);

		rpc.set(MainContext.MainThreadTerminalService, this.createPartialActor('MainThreadTerminalService', {
			$registerProcessSupport: (isSupported: boolean) => {
				this.recordCall('MainThreadTerminalService', '$registerProcessSupport');
				this.startupRegistrations.push({
					actor: 'MainThreadTerminalService',
					method: '$registerProcessSupport',
					detail: { isSupported },
				});
			},
		}) as never);

		rpc.set(MainContext.MainThreadSearch, this.createPartialActor('MainThreadSearch', {
			$registerTextSearchProvider: (handle: number, scheme: string) => {
				this.recordCall('MainThreadSearch', '$registerTextSearchProvider');
				this.startupRegistrations.push({
					actor: 'MainThreadSearch',
					method: '$registerTextSearchProvider',
					detail: { handle, scheme },
				});
			},
		}) as never);

		rpc.set(MainContext.MainThreadTask, this.createPartialActor('MainThreadTask', {
			$registerSupportedExecutions: async (custom?: boolean, shell?: boolean, proc?: boolean) => {
				this.recordCall('MainThreadTask', '$registerSupportedExecutions');
				this.startupRegistrations.push({
					actor: 'MainThreadTask',
					method: '$registerSupportedExecutions',
					detail: { custom, shell, process: proc },
				});
			},
			$registerTaskSystem: (scheme: string, info: unknown) => {
				this.recordCall('MainThreadTask', '$registerTaskSystem');
				this.startupRegistrations.push({
					actor: 'MainThreadTask',
					method: '$registerTaskSystem',
					detail: { scheme, info },
				});
			},
		}) as never);

		rpc.set(MainContext.MainThreadDebugService, this.createPartialActor('MainThreadDebugService', {
			$registerDebugTypes: (debugTypes: string[]) => {
				this.recordCall('MainThreadDebugService', '$registerDebugTypes');
				this.startupRegistrations.push({
					actor: 'MainThreadDebugService',
					method: '$registerDebugTypes',
					detail: { debugTypes },
				});
			},
		}) as never);

		// --- MainThreadErrors / Console / Logger / Telemetry ---
		rpc.set(MainContext.MainThreadErrors, this.createPartialActor('MainThreadErrors', {
			$onUnexpectedError: (err: unknown) => {
				this.recordCall('MainThreadErrors', '$onUnexpectedError');
				this.unexpectedErrors.push(err);
			},
		}) as never);

		rpc.set(MainContext.MainThreadConsole, this.createPartialActor('MainThreadConsole', {
			$logExtensionHostMessage: (entry: unknown) => {
				this.recordCall('MainThreadConsole', '$logExtensionHostMessage');
				this.consoleEntries.push(entry);
			},
		}) as never);

		rpc.set(MainContext.MainThreadLogger, this.createPartialActor('MainThreadLogger', {
			$log: (file: UriComponents, messages: [LogLevel, string][]) => {
				this.recordCall('MainThreadLogger', '$log');
				if (!file || !Array.isArray(messages) || messages.length === 0) {
					return;
				}
				const fileKey = URI.revive(file).toString();
				const rec = this.outputChannelsByFile.get(fileKey);
				if (!rec) {
					return;
				}
				let text = '';
				for (const entry of messages) {
					if (!Array.isArray(entry) || entry.length < 2) continue;
					const rawMsg = typeof entry[1] === 'string' ? entry[1] : String(entry[1] ?? '');
					text += rec.isLogChannel ? (rawMsg.endsWith('\n') ? rawMsg : `${rawMsg}\n`) : rawMsg;
				}
				if (text.length === 0) {
					return;
				}
				this.appendOutputChannelBytes(rec, text);
				this.emitEvent('ui/outputChannelUpdate', {
					channelId: rec.channelId,
					label: rec.label,
					kind: 'append',
					content: text,
				});
			},
			$flush: async () => {
				this.recordCall('MainThreadLogger', '$flush');
			},
			$createLogger: async (file: UriComponents, options?: ILoggerOptions) => {
				this.recordCall('MainThreadLogger', '$createLogger');
				const opts = options as (ILoggerOptions & { id?: string; name?: string; extensionId?: string; hidden?: boolean }) | undefined;
				if (
					file &&
					opts &&
					typeof opts.id === 'string' &&
					typeof opts.name === 'string' &&
					typeof opts.extensionId === 'string' &&
					opts.extensionId.length > 0 &&
					!opts.hidden
				) {
					const fileKey = URI.revive(file).toString();
					if (!this.outputChannelsByFile.has(fileKey) && !this.outputChannelsById.has(opts.id)) {
						const rec: OutputChannelRecord = {
							channelId: opts.id,
							label: opts.name,
							fileKey,
							isLogChannel: true,
							chunks: [],
							baseByteOffset: 0,
							totalBytes: 0,
						};
						this.outputChannelsById.set(rec.channelId, rec);
						this.outputChannelsByFile.set(fileKey, rec);
						this.emitEvent('ui/outputChannelUpdate', {
							channelId: rec.channelId,
							label: rec.label,
							kind: 'register',
							content: '',
						});
					}
				}
			},
			$registerLogger: async () => {
				this.recordCall('MainThreadLogger', '$registerLogger');
			},
			$deregisterLogger: async () => {
				this.recordCall('MainThreadLogger', '$deregisterLogger');
			},
			$setVisibility: async () => {
				this.recordCall('MainThreadLogger', '$setVisibility');
			},
		}) as never);

		rpc.set(MainContext.MainThreadTelemetry, this.createPartialActor('MainThreadTelemetry', {
			$publicLog: () => {
				this.recordCall('MainThreadTelemetry', '$publicLog');
			},
			$publicLog2: () => {
				this.recordCall('MainThreadTelemetry', '$publicLog2');
			},
		}) as never);

		// --- MainThreadFileSystem (startup provider registration only; file ops trap as unsupported) ---
		rpc.set(MainContext.MainThreadFileSystem, this.createPartialActor('MainThreadFileSystem', {
			$registerFileSystemProvider: async (handle: number, scheme: string) => {
				this.recordCall('MainThreadFileSystem', '$registerFileSystemProvider');
				this.startupRegistrations.push({
					actor: 'MainThreadFileSystem',
					method: '$registerFileSystemProvider',
					detail: { handle, scheme },
				});
			},
			$unregisterProvider: () => {
				this.recordCall('MainThreadFileSystem', '$unregisterProvider');
			},
			$onFileSystemChange: () => {
				this.recordCall('MainThreadFileSystem', '$onFileSystemChange');
			},
			$ensureActivation: async () => {
				this.recordCall('MainThreadFileSystem', '$ensureActivation');
			},
			$mkdir: async (uriComponents: UriComponents) => {
				this.recordCall('MainThreadFileSystem', '$mkdir');
				const uri = URI.revive(uriComponents);
				if (uri.scheme === 'awacode-log') {
					mkdirSync(uri.fsPath, { recursive: true });
					return;
				}
				const sig = 'MainThreadFileSystem.$mkdir';
				this.unsupportedCalls.push(sig);
				throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
			},
		}) as never);

		// --- MainThreadLocalization ---
		rpc.set(MainContext.MainThreadLocalization, this.createPartialActor('MainThreadLocalization', {
			$fetchBuiltInBundleUri: async () => {
				this.recordCall('MainThreadLocalization', '$fetchBuiltInBundleUri');
				return undefined;
			},
		}) as never);

		// --- MainThreadWorkspace (safe startup queries only) ---
		rpc.set(MainContext.MainThreadWorkspace, this.createPartialActor('MainThreadWorkspace', {
			$resolveProxy: async () => {
				this.recordCall('MainThreadWorkspace', '$resolveProxy');
				return undefined;
			},
			$lookupAuthorization: async () => {
				this.recordCall('MainThreadWorkspace', '$lookupAuthorization');
				return undefined;
			},
			$lookupKerberosAuthorization: async () => {
				this.recordCall('MainThreadWorkspace', '$lookupKerberosAuthorization');
				return undefined;
			},
			$loadCertificates: async () => {
				this.recordCall('MainThreadWorkspace', '$loadCertificates');
				return [];
			},
			$checkExists: async () => {
				this.recordCall('MainThreadWorkspace', '$checkExists');
				return false;
			},
		}) as never);

		// --- MainThreadDocuments ---
		rpc.set(MainContext.MainThreadDocuments, this.createPartialActor('MainThreadDocuments', {
			$tryOpenDocument: async (uriComponents: UriComponents, options?: { encoding?: string }) => {
				this.recordCall('MainThreadDocuments', '$tryOpenDocument');
				const uri = URI.revive(uriComponents);
				const key = uri.toString();
				if (this.syncedDocuments.has(key)) {
					return uri;
				}
				try {
					const res = await this.invokeHostCallback<{ uri?: string | null; rejectionReason?: string | null }>(
						'openDocument',
						{ uri: key, encoding: options?.encoding ?? null }
					);
					if (res?.uri) {
						const openedUri = URI.parse(res.uri);
						if (!this.syncedDocuments.has(openedUri.toString())) {
							throw new Error(
								`[AwA.Code Bridge] openDocument returned '${openedUri.toString()}' before publishing the document to the host.`
							);
						}
						return openedUri;
					}
					throw new Error(
						res?.rejectionReason || `[AwA.Code Bridge] Document not synced with host: ${key}`
					);
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						throw new Error(`[AwA.Code Bridge] Document not synced with host: ${key}`);
					}
					throw err;
				}
			},
			$trySaveDocument: async (uriComponents: UriComponents): Promise<boolean> => {
				this.recordCall('MainThreadDocuments', '$trySaveDocument');
				const uri = URI.revive(uriComponents);
				try {
					const res = await this.invokeHostCallback<{ saved?: boolean }>('saveDocument', {
						uri: uri.toString(),
					});
					return Boolean(res?.saved);
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						const sig = 'MainThreadDocuments.$trySaveDocument';
						this.unsupportedCalls.push(sig);
						throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
					}
					throw err;
				}
			},
		}) as never);

		// --- MainThreadTextEditors ---
		rpc.set(MainContext.MainThreadTextEditors, this.createPartialActor('MainThreadTextEditors', {
			$tryShowTextDocument: async (
				resource: UriComponents,
				options: ITextDocumentShowOptions
			): Promise<string | undefined> => {
				this.recordCall('MainThreadTextEditors', '$tryShowTextDocument');
				const uri = URI.revive(resource);
				try {
					const res = await this.invokeHostCallback<{ editorId?: string | null; rejectionReason?: string | null }>(
						'showTextDocument',
						{
							uri: uri.toString(),
							viewColumn: editorGroupColumnToViewColumn(options?.position),
							preserveFocus: Boolean(options?.preserveFocus),
							pinned: typeof options?.pinned === 'boolean' ? options.pinned : null,
							selection: options?.selection
								? {
										startLineNumber: options.selection.startLineNumber,
										startColumn: options.selection.startColumn,
										endLineNumber: options.selection.endLineNumber,
										endColumn: options.selection.endColumn,
									}
								: null,
						}
					);
					if (!res?.editorId) {
						return undefined;
					}
					// Upstream extHostTextEditors.ts:85 immediately calls getEditor(editorId).
					// Enforce that the workbench published the view via $acceptDocumentsAndEditorsDelta first.
					if (!this.syncedEditors.has(res.editorId)) {
						throw new Error(
							`[AwA.Code Bridge] showTextDocument returned editorId '${res.editorId}' before it was published via syncDocumentsAndEditorsDelta.`
						);
					}
					return res.editorId;
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						const sig = 'MainThreadTextEditors.$tryShowTextDocument';
						this.unsupportedCalls.push(sig);
						throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
					}
					throw err;
				}
			},
			$tryApplyEdits: async (
				id: string,
				modelVersionId: number,
				edits: ISingleEditOperation[],
				opts: IApplyEditsOptions
			): Promise<boolean> => {
				this.recordCall('MainThreadTextEditors', '$tryApplyEdits');
				const editor = this.syncedEditors.get(id);
				if (!editor) {
					// Matches upstream mainThreadEditors.ts:344: reject when source view is released/unknown.
					throw new Error(`Illegal argument: TextEditor(${id})`);
				}

				const wireEdits = (edits ?? []).map(edit => ({
					range: {
						startLineNumber: edit.range.startLineNumber,
						startColumn: edit.range.startColumn,
						endLineNumber: edit.range.endLineNumber,
						endColumn: edit.range.endColumn,
					},
					text: edit.text ?? '',
					forceMoveMarkers: Boolean(edit.forceMoveMarkers),
				}));

				try {
					const res = await this.invokeHostCallback<{ applied?: boolean; rejectionReason?: string | null }>(
						'applyTextEditorEdits',
						{
							editorId: id,
							documentUri: editor.documentUri,
							documentVersionId: modelVersionId,
							edits: wireEdits,
							undoStopBefore: Boolean(opts?.undoStopBefore),
							undoStopAfter: Boolean(opts?.undoStopAfter),
							setEndOfLine: mapUpstreamEol(opts?.setEndOfLine),
						}
					);
					return Boolean(res?.applied);
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						const sig = 'MainThreadTextEditors.$tryApplyEdits';
						this.unsupportedCalls.push(sig);
						throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
					}
					throw err;
				}
			},
			$trySetSelections: async (id: string, selections: ISelection[]): Promise<void> => {
				this.recordCall('MainThreadTextEditors', '$trySetSelections');
				const editor = this.syncedEditors.get(id);
				if (!editor) {
					throw new Error(`Illegal argument: TextEditor(${id})`);
				}
				try {
					await this.invokeHostCallback('setSelections', {
						editorId: id,
						documentUri: editor.documentUri,
						selections: (selections ?? []).map(s => ({
							selectionStartLineNumber: s.selectionStartLineNumber,
							selectionStartColumn: s.selectionStartColumn,
							positionLineNumber: s.positionLineNumber,
							positionColumn: s.positionColumn,
						})),
					});
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						const sig = 'MainThreadTextEditors.$trySetSelections';
						this.unsupportedCalls.push(sig);
						throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
					}
					throw err;
				}
			},
		}) as never);

		// --- MainThreadBulkEdits ---
		rpc.set(MainContext.MainThreadBulkEdits, this.createPartialActor('MainThreadBulkEdits', {
			$tryApplyWorkspaceEdit: async (
				workspaceEditDto: SerializableObjectWithBuffers<IWorkspaceEditDto>,
				undoRedoGroupId?: number,
				isRefactoring?: boolean,
				undoStopBefore?: boolean,
				undoStopAfter?: boolean
			): Promise<boolean> => {
				this.recordCall('MainThreadBulkEdits', '$tryApplyWorkspaceEdit');
				const dto: IWorkspaceEditDto | undefined =
					workspaceEditDto instanceof SerializableObjectWithBuffers
						? workspaceEditDto.value
						: ((workspaceEditDto as unknown as { value?: IWorkspaceEditDto })?.value ??
							(workspaceEditDto as unknown as IWorkspaceEditDto));

				const entries = Array.isArray(dto?.edits) ? dto.edits : [];
				const textEdits: Array<Record<string, unknown>> = [];
				const unsupportedOperations: Array<{ kind: string; detail: string }> = [];

				for (const rawEntry of entries) {
					const entry = rawEntry as Record<string, any>;
					if (!entry || typeof entry !== 'object') {
						unsupportedOperations.push({ kind: 'unknown', detail: 'Non-object workspace edit entry.' });
						continue;
					}
					if ('oldResource' in entry || 'newResource' in entry) {
						const oldUri = entry.oldResource ? URI.revive(entry.oldResource).toString() : null;
						const newUri = entry.newResource ? URI.revive(entry.newResource).toString() : null;
						unsupportedOperations.push({
							kind: 'fileEdit',
							detail: `Resource file edit (${oldUri ?? 'create'} -> ${newUri ?? 'delete'}) is not supported.`,
						});
						continue;
					}
					if ('cellEdit' in entry || 'notebookVersionId' in entry) {
						const resUri = entry.resource ? URI.revive(entry.resource).toString() : 'unknown';
						unsupportedOperations.push({
							kind: 'cellEdit',
							detail: `Notebook cell edit (${resUri}) is not supported.`,
						});
						continue;
					}
					if (entry.textEdit && entry.textEdit.insertAsSnippet === true) {
						const resUri = entry.resource ? URI.revive(entry.resource).toString() : 'unknown';
						unsupportedOperations.push({
							kind: 'snippetEdit',
							detail: `Snippet text edit (${resUri}) is not supported.`,
						});
						continue;
					}
					if (!entry.textEdit || !entry.resource || !entry.textEdit.range) {
						unsupportedOperations.push({
							kind: 'unknown',
							detail: 'Workspace edit entry is missing resource, textEdit, or range.',
						});
						continue;
					}

					const uri = URI.revive(entry.resource);
					const range = entry.textEdit.range as IRange;
					// Preserve optional versionId faithfully: never fabricate active doc or latest version when absent.
					const versionId = typeof entry.versionId === 'number' ? entry.versionId : null;
					textEdits.push({
						uri: uri.toString(),
						range: {
							startLineNumber: range.startLineNumber,
							startColumn: range.startColumn,
							endLineNumber: range.endLineNumber,
							endColumn: range.endColumn,
						},
						text: typeof entry.textEdit.text === 'string' ? entry.textEdit.text : '',
						versionId,
						newEol: mapUpstreamEol(entry.textEdit.eol),
						forceMoveMarkers: false,
						metadataLabel: typeof entry.metadata?.label === 'string' ? entry.metadata.label : null,
						metadataNeedsConfirmation: Boolean(entry.metadata?.needsConfirmation),
					});
				}

				// Atomic whole-batch rejection when any resource, cell, snippet, or unknown op is present.
				if (unsupportedOperations.length > 0) {
					this.rejectedWorkspaceEdits.push({
						reason: 'unsupported_operations',
						detail: { unsupportedOperations, textEditCount: textEdits.length },
					});
					return false;
				}

				try {
					const res = await this.invokeHostCallback<{ applied?: boolean; rejectionReason?: string | null }>(
						'applyWorkspaceEdit',
						{
							textEdits,
							unsupportedOperations: [],
							undoRedoGroupId: typeof undoRedoGroupId === 'number' ? undoRedoGroupId : null,
							isRefactoring: Boolean(isRefactoring),
							undoStopBefore: typeof undoStopBefore === 'boolean' ? undoStopBefore : null,
							undoStopAfter: typeof undoStopAfter === 'boolean' ? undoStopAfter : null,
						}
					);
					if (!res?.applied) {
						this.rejectedWorkspaceEdits.push({
							reason: res?.rejectionReason ?? 'rejected_by_host',
							detail: { textEditCount: textEdits.length },
						});
						return false;
					}
					return true;
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						const sig = 'MainThreadBulkEdits.$tryApplyWorkspaceEdit';
						this.unsupportedCalls.push(sig);
						throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
					}
					throw err;
				}
			},
			$tryApplyWorkspaceEditSequence: async (
				_stepsDto: SerializableObjectWithBuffers<IWorkspaceEditStepDto[]>
			): Promise<boolean> => {
				this.recordCall('MainThreadBulkEdits', '$tryApplyWorkspaceEditSequence');
				const sig = 'MainThreadBulkEdits.$tryApplyWorkspaceEditSequence';
				this.unsupportedCalls.push(sig);
				this.rejectedWorkspaceEdits.push({
					reason: 'unsupported_operations',
					detail: { unsupportedOperations: [{ kind: 'steppedSequence', detail: 'Stepped workspace edits are not supported.' }] },
				});
				return false;
			},
		}) as never);

		// --- MainThreadQuickOpen ($show / $setItems / $setError / $input / $createOrUpdate / $dispose) ---
		rpc.set(MainContext.MainThreadQuickOpen, this.createPartialActor('MainThreadQuickOpen', {
			$show: async (
				instance: number,
				options: IPickOptions<TransferQuickPickItem>,
				token: CancellationToken
			): Promise<number | number[] | undefined> => {
				this.recordCall('MainThreadQuickOpen', '$show');
				if (token?.isCancellationRequested) {
					return undefined;
				}

				let resolveCancelled!: () => void;
				const cancelledPromise = new Promise<'cancelled'>(r => {
					resolveCancelled = () => r('cancelled');
				});

				const record: ActiveQuickPickRecord = {
					instance,
					canPickMany: Boolean(options?.canPickMany),
					validHandles: new Set<number>(),
					itemsReceived: false,
					cancel: () => resolveCancelled(),
				};
				this.activeQuickPicks.set(instance, record);

				const tokenSub = token?.onCancellationRequested?.(() => {
					this.emitEvent('quickPickCancelled', { instance });
					record.cancel();
				});

				// No artificial callback timer: interactive UI pick is bounded by user action, token, $setError, or disconnect.
				const cbPromise = this.invokeHostCallback<{
					accepted?: boolean;
					selectedHandle?: number | null;
					selectedHandles?: number[] | null;
				}>(
					'showQuickPick',
					{
						instance,
						options: {
							title: options?.title ?? null,
							placeHolder: options?.placeHolder ?? null,
							prompt: options?.prompt ?? null,
							matchOnDescription: Boolean(options?.matchOnDescription),
							matchOnDetail: Boolean(options?.matchOnDetail),
							ignoreFocusLost: Boolean(options?.ignoreFocusLost),
							canPickMany: Boolean(options?.canPickMany),
						},
					},
					0
				);
				// Prevent unhandled rejection if cancellation wins the race before callback settles.
				cbPromise.catch(() => {});

				try {
					const winner = await Promise.race([
						cbPromise.then(value => ({ kind: 'result' as const, value })),
						cancelledPromise.then(() => ({ kind: 'cancelled' as const })),
					]);

					if (winner.kind === 'cancelled') {
						return undefined;
					}

					const res = winner.value;
					if (!res?.accepted) {
						return undefined;
					}

					if (record.canPickMany) {
						const handles = Array.isArray(res.selectedHandles) ? res.selectedHandles : [];
						for (const handle of handles) {
							if (!Number.isInteger(handle) || (record.itemsReceived && !record.validHandles.has(handle))) {
								throw new Error(`[AwA.Code Bridge] Invalid QuickPick selected handle: ${String(handle)}`);
							}
						}
						return handles;
					} else {
						const handle = res.selectedHandle;
						if (typeof handle !== 'number') {
							return undefined;
						}
						if (!Number.isInteger(handle) || (record.itemsReceived && !record.validHandles.has(handle))) {
							throw new Error(`[AwA.Code Bridge] Invalid QuickPick selected handle: ${String(handle)}`);
						}
						return handle;
					}
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						const sig = 'MainThreadQuickOpen.$show';
						this.unsupportedCalls.push(sig);
						throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
					}
					throw err;
				} finally {
					tokenSub?.dispose();
					this.activeQuickPicks.delete(instance);
				}
			},
			$setItems: async (instance: number, items: TransferQuickPickItemOrSeparator[]): Promise<void> => {
				this.recordCall('MainThreadQuickOpen', '$setItems');
				const record = this.activeQuickPicks.get(instance);
				if (!record) {
					// Widget closed or failed before items resolved; matches upstream MainThreadQuickOpen.$setItems.
					return;
				}
				const wireItems = normalizeQuickPickItems(items, record.validHandles);
				record.itemsReceived = true;
				this.emitEvent('quickPickItems', { instance, items: wireItems });
			},
			$setError: async (instance: number, error: Error): Promise<void> => {
				this.recordCall('MainThreadQuickOpen', '$setError');
				const record = this.activeQuickPicks.get(instance);
				if (!record) {
					return;
				}
				let message: string;
				if (error instanceof Error && error.message) {
					message = error.message;
				} else if (typeof error === 'string' && error.length > 0) {
					message = error;
				} else if (typeof error === 'object' && error !== null && 'message' in error && typeof (error as { message?: unknown }).message === 'string') {
					message = (error as { message: string }).message;
				} else if (typeof error === 'object' && error !== null) {
					const serialized = JSON.stringify(error);
					message = serialized && serialized !== '{}' ? serialized : 'QuickPick items provider failed.';
				} else {
					message = String(error || 'QuickPick items provider failed.');
				}
				this.emitEvent('quickPickError', { instance, message });
				this.activeQuickPicks.delete(instance);
				record.cancel();
			},
			$input: async (
				options: IInputBoxOptions | undefined,
				validateInput: boolean,
				token: CancellationToken
			): Promise<string | undefined> => {
				this.recordCall('MainThreadQuickOpen', '$input');
				if (token?.isCancellationRequested) {
					return undefined;
				}

				const instance = this.nextInputBoxInstance++;
				let resolveCancelled!: () => void;
				const cancelledPromise = new Promise<'cancelled'>(r => {
					resolveCancelled = () => r('cancelled');
				});

				const isPassword = Boolean(options?.password);
				const record: ActiveInputBoxRecord = {
					instance,
					hasValidator: Boolean(validateInput),
					password: isPassword,
					cancel: () => resolveCancelled(),
				};
				this.activeInputBoxes.set(instance, record);

				const tokenSub = token?.onCancellationRequested?.(() => {
					this.emitEvent('inputBoxCancelled', { instance });
					record.cancel();
				});

				const valueSel = Array.isArray(options?.valueSelection) && options!.valueSelection!.length >= 2
					? options!.valueSelection!
					: null;

				// Interactive UI callback (no artificial timer); never log password or raw input values.
				const cbPromise = this.invokeHostCallback<{
					accepted?: boolean;
					value?: string | null;
				}>(
					'showInputBox',
					{
						instance,
						options: {
							title: options?.title ?? null,
							value: options?.value ?? null,
							valueSelectionStart: typeof valueSel?.[0] === 'number' ? valueSel[0] : null,
							valueSelectionEnd: typeof valueSel?.[1] === 'number' ? valueSel[1] : null,
							prompt: options?.prompt ?? null,
							placeHolder: options?.placeHolder ?? null,
							password: isPassword,
							ignoreFocusOut: Boolean(options?.ignoreFocusOut),
							hasValidator: Boolean(validateInput),
						},
					},
					0
				);
				cbPromise.catch(() => {});

				try {
					const winner = await Promise.race([
						cbPromise.then(value => ({ kind: 'result' as const, value })),
						cancelledPromise.then(() => ({ kind: 'cancelled' as const })),
					]);

					if (winner.kind === 'cancelled') {
						return undefined;
					}

					const res = winner.value;
					if (!res?.accepted) {
						return undefined;
					}

					return typeof res.value === 'string' ? res.value : '';
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						const sig = 'MainThreadQuickOpen.$input';
						this.unsupportedCalls.push(sig);
						throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
					}
					throw err;
				} finally {
					tokenSub?.dispose();
					this.activeInputBoxes.delete(instance);
				}
			},
			$createOrUpdate: async (params: TransferQuickInput): Promise<void> => {
				this.recordCall('MainThreadQuickOpen', '$createOrUpdate');
				if (!params || typeof params.id !== 'number') {
					throw new Error('[AwA.Code Bridge] Invalid TransferQuickInput payload: missing numeric id.');
				}

				let record = this.activeQuickInputs.get(params.id);
				const isNew = !record;
				if (!record) {
					const kind: 'quickPick' | 'inputBox' = params.type === 'inputBox' ? 'inputBox' : 'quickPick';
					record = {
						sessionId: params.id,
						state: {
							sessionId: params.id,
							kind,
							updateSequence: 0,
							visible: false,
							enabled: true,
							busy: false,
							ignoreFocusOut: true,
							title: null,
							step: null,
							totalSteps: null,
							value: '',
							valueSelectionStart: null,
							valueSelectionEnd: null,
							placeholder: null,
							prompt: null,
							password: false,
							validationMessage: null,
							validationSeverity: 0,
							canSelectMany: false,
							matchOnDescription: true,
							matchOnDetail: true,
							sortByLabel: true,
							keepScrollPosition: false,
							buttons: [],
							items: [],
							activeItemHandles: [],
							selectedItemHandles: [],
						},
						validItemHandles: new Set<number>(),
						validButtonHandles: new Set<number>(),
						validItemButtonHandles: new Map<number, Set<number>>(),
					};
					this.activeQuickInputs.set(params.id, record);
				}

				const s = record.state;
				s.updateSequence++;

				const changedProperties: string[] = [];
				const patch = params as Record<string, unknown>;
				for (const key of Object.keys(patch)) {
					if (key === 'id') continue;
					changedProperties.push(key);
				}

				if (typeof patch.type === 'string' && (patch.type === 'quickPick' || patch.type === 'inputBox')) {
					s.kind = patch.type;
				}
				if ('visible' in patch) s.visible = Boolean(patch.visible);
				if ('enabled' in patch) s.enabled = patch.enabled !== false;
				if ('busy' in patch) s.busy = Boolean(patch.busy);
				if ('ignoreFocusOut' in patch) s.ignoreFocusOut = Boolean(patch.ignoreFocusOut);
				if ('title' in patch) s.title = typeof patch.title === 'string' ? patch.title : null;
				if ('step' in patch) s.step = typeof patch.step === 'number' ? patch.step : null;
				if ('totalSteps' in patch) s.totalSteps = typeof patch.totalSteps === 'number' ? patch.totalSteps : null;
				if ('value' in patch) s.value = typeof patch.value === 'string' ? patch.value : null;
				if ('valueSelection' in patch) {
					const sel = patch.valueSelection;
					if (Array.isArray(sel) && sel.length >= 2 && typeof sel[0] === 'number' && typeof sel[1] === 'number') {
						s.valueSelectionStart = sel[0];
						s.valueSelectionEnd = sel[1];
					} else {
						s.valueSelectionStart = null;
						s.valueSelectionEnd = null;
					}
				}
				if ('placeholder' in patch) s.placeholder = typeof patch.placeholder === 'string' ? patch.placeholder : null;
				if ('prompt' in patch) s.prompt = typeof patch.prompt === 'string' ? patch.prompt : null;
				if ('password' in patch) s.password = Boolean(patch.password);
				if ('validationMessage' in patch) {
					const norm = normalizeValidationMessage(patch.validationMessage);
					s.validationMessage = norm.message;
					s.validationSeverity = norm.severity;
				}
				if ('canSelectMany' in patch) s.canSelectMany = Boolean(patch.canSelectMany);
				if ('matchOnDescription' in patch) s.matchOnDescription = Boolean(patch.matchOnDescription);
				if ('matchOnDetail' in patch) s.matchOnDetail = Boolean(patch.matchOnDetail);
				if ('sortByLabel' in patch) s.sortByLabel = patch.sortByLabel !== false;
				if ('keepScrollPosition' in patch) s.keepScrollPosition = Boolean(patch.keepScrollPosition);

				if ('buttons' in patch) {
					const rawButtons = Array.isArray(patch.buttons) ? (patch.buttons as TransferQuickInputButton[]) : [];
					s.buttons = rawButtons.map(normalizeQuickInputButton);
					record.validButtonHandles.clear();
					for (const b of s.buttons) {
						record.validButtonHandles.add(b.handle);
					}
				}

				if ('items' in patch) {
					const rawItems = Array.isArray(patch.items) ? (patch.items as TransferQuickPickItemOrSeparator[]) : [];
					s.items = normalizeQuickPickItems(rawItems, record.validItemHandles, record.validItemButtonHandles);
				}

				if ('activeItems' in patch) {
					s.activeItemHandles = Array.isArray(patch.activeItems)
						? (patch.activeItems as unknown[]).filter((h): h is number => typeof h === 'number' && Number.isInteger(h))
						: [];
				}

				if ('selectedItems' in patch) {
					s.selectedItemHandles = Array.isArray(patch.selectedItems)
						? (patch.selectedItems as unknown[]).filter((h): h is number => typeof h === 'number' && Number.isInteger(h))
						: [];
				}

				try {
					await this.invokeHostCallback('createOrUpdateQuickInput', {
						state: s,
						changedProperties,
					});
				} catch (err) {
					if (isNew) {
						this.activeQuickInputs.delete(params.id);
					}
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						const sig = 'MainThreadQuickOpen.$createOrUpdate';
						this.unsupportedCalls.push(sig);
						throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
					}
					throw err;
				}
			},
			$dispose: async (id: number): Promise<void> => {
				this.recordCall('MainThreadQuickOpen', '$dispose');
				this.activeQuickInputs.delete(id);
				if (this.isShuttingDown || this.disconnected) {
					return;
				}
				try {
					await this.invokeHostCallback('disposeQuickInput', { sessionId: id });
				} catch (err) {
					if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
						// If host didn't register QuickInput sessions, $createOrUpdate already reported unsupported.
						return;
					}
					throw err;
				}
			},
		}) as never);

		// --- MainThreadStatusBar ($setEntry / $disposeEntry) ---
		rpc.set(MainContext.MainThreadStatusBar, this.createPartialActor('MainThreadStatusBar', {
			$setEntry: (
				id: string,
				statusId: string,
				extensionId: string | undefined,
				statusName: string,
				text: string,
				tooltip: IMarkdownString | string | undefined,
				_hasTooltipProvider: boolean,
				command: ICommandDto | undefined,
				color: string | { id: string } | undefined,
				backgroundColor: string | { id: string } | undefined,
				alignLeft: boolean,
				priority: number | undefined,
				_accessibilityInformation: IAccessibilityInformation | undefined
			): void => {
				this.recordCall('MainThreadStatusBar', '$setEntry');
				const cmd = extractCommandWire(command);
				const entry: WireStatusBarEntry = {
					entryId: String(id),
					id: typeof statusId === 'string' && statusId.length > 0 ? statusId : String(id),
					name: typeof statusName === 'string' ? statusName : '',
					text: typeof text === 'string' ? text : '',
					tooltip: extractMarkdownOrString(tooltip),
					alignment: alignLeft ? 0 : 1,
					priority: typeof priority === 'number' && Number.isFinite(priority) ? priority : null,
					commandId: cmd.commandId,
					commandArgumentsJson: cmd.commandArgumentsJson,
					color: extractThemeOrColorString(color),
					backgroundColor: extractThemeOrColorString(backgroundColor),
					extensionId: typeof extensionId === 'string' && extensionId.length > 0 ? extensionId : null,
				};
				this.statusBarEntries.set(entry.entryId, entry);
				this.emitEvent('ui/statusBarSet', entry as unknown as Record<string, unknown>);
			},
			$disposeEntry: (id: string): void => {
				this.recordCall('MainThreadStatusBar', '$disposeEntry');
				const entryId = String(id);
				this.statusBarEntries.delete(entryId);
				this.emitEvent('ui/statusBarDispose', { entryId });
			},
		}) as never);

		// --- MainThreadTreeViews ---
		rpc.set(MainContext.MainThreadTreeViews, this.createPartialActor('MainThreadTreeViews', {
			$registerTreeViewDataProvider: async (
				treeViewId: string,
				options: {
					showCollapseAll?: boolean;
					canSelectMany?: boolean;
					dropMimeTypes?: readonly string[];
					dragMimeTypes?: readonly string[];
					hasHandleDrag?: boolean;
					hasHandleDrop?: boolean;
					manuallyManageCheckboxes?: boolean;
				}
			): Promise<void> => {
				this.recordCall('MainThreadTreeViews', '$registerTreeViewDataProvider');
				const reg: WireTreeViewRegistration = {
					treeViewId,
					showCollapseAll: Boolean(options?.showCollapseAll),
					canSelectMany: Boolean(options?.canSelectMany),
					title: this.findContributedViewTitle(treeViewId),
					description: null,
					message: null,
					badgeValue: null,
					badgeTooltip: null,
				};
				this.registeredTreeViews.set(treeViewId, reg);
				this.emitEvent('ui/treeViewRegister', { ...reg });
			},
			$refresh: async (treeViewId: string, itemsToRefresh?: Record<string, ITreeItem>): Promise<void> => {
				this.recordCall('MainThreadTreeViews', '$refresh');
				const itemHandles = itemsToRefresh && typeof itemsToRefresh === 'object'
					? Object.keys(itemsToRefresh)
					: [];
				this.emitEvent('ui/treeViewRefresh', { treeViewId, itemHandles });
			},
			$reveal: async (
				treeViewId: string,
				itemInfo: { item: ITreeItem; parentChain: ITreeItem[] } | undefined,
				options: IRevealOptions
			): Promise<void> => {
				this.recordCall('MainThreadTreeViews', '$reveal');
				this.emitEvent('ui/treeViewReveal', {
					treeViewId,
					itemHandle: itemInfo?.item?.handle ?? null,
					select: Boolean(options?.select),
					focus: Boolean(options?.focus),
					expand: options?.expand ?? false,
				});
			},
			$setMessage: (treeViewId: string, message: string | IMarkdownString): void => {
				this.recordCall('MainThreadTreeViews', '$setMessage');
				const reg = this.getOrCreateTreeViewRegistration(treeViewId);
				const text = extractMarkdownOrString(message);
				reg.message = text && text.length > 0 ? text : null;
				this.emitEvent('ui/treeViewMetadata', { ...reg });
			},
			$setTitle: (treeViewId: string, title: string, description: string | undefined): void => {
				this.recordCall('MainThreadTreeViews', '$setTitle');
				const reg = this.getOrCreateTreeViewRegistration(treeViewId);
				reg.title = typeof title === 'string' ? title : null;
				reg.description = typeof description === 'string' ? description : null;
				this.emitEvent('ui/treeViewMetadata', { ...reg });
			},
			$setBadge: (treeViewId: string, badge: IViewBadge | undefined): void => {
				this.recordCall('MainThreadTreeViews', '$setBadge');
				const reg = this.getOrCreateTreeViewRegistration(treeViewId);
				if (badge && typeof badge.value === 'number') {
					reg.badgeValue = Math.floor(Math.abs(badge.value));
					reg.badgeTooltip = typeof badge.tooltip === 'string' ? badge.tooltip : null;
				} else {
					reg.badgeValue = null;
					reg.badgeTooltip = null;
				}
				this.emitEvent('ui/treeViewMetadata', { ...reg });
			},
			$disposeTree: async (treeViewId: string): Promise<void> => {
				this.recordCall('MainThreadTreeViews', '$disposeTree');
				this.registeredTreeViews.delete(treeViewId);
				this.emitEvent('ui/treeViewDispose', { treeViewId });
			},
			$logResolveTreeNodeFailure: (_extensionId: string): void => {
				this.recordCall('MainThreadTreeViews', '$logResolveTreeNodeFailure');
			},
		}) as never);

		// --- MainThreadMessageService ---
		rpc.set(MainContext.MainThreadMessageService, this.createPartialActor('MainThreadMessageService', {
			$showMessage: async (
				severity: number,
				message: string,
				options: MainThreadMessageOptions,
				commands: { title: string; isCloseAffordance: boolean; handle: number }[]
			): Promise<number | undefined> => {
				this.recordCall('MainThreadMessageService', '$showMessage');
				const normalizedSeverity = severity === 2 || severity === 3 ? severity : 1;
				const source = typeof options?.source?.label === 'string' && options.source.label.length > 0
					? options.source.label
					: typeof options?.source?.identifier?.value === 'string' && options.source.identifier.value.length > 0
						? options.source.identifier.value
						: null;
				const actions = Array.isArray(commands)
					? commands.map(c => ({
							handle: c.handle,
							title: typeof c.title === 'string' ? c.title : '',
							isCloseAffordance: Boolean(c.isCloseAffordance),
						}))
					: [];

				try {
					const res = await this.invokeHostCallback<{ selectedHandle?: number | null }>(
						'ui/showMessage',
						{
							severity: normalizedSeverity,
							message: typeof message === 'string' ? message : String(message ?? ''),
							source,
							detail: typeof options?.detail === 'string' ? options.detail : null,
							modal: Boolean(options?.modal),
							actions,
						},
						0
					);
					if (typeof res?.selectedHandle === 'number' && Number.isInteger(res.selectedHandle)) {
						return res.selectedHandle;
					}
					return undefined;
				} catch (err) {
					if (
						err instanceof HostCallbackError &&
						(err.code === 'UNSUPPORTED_HOST_CALLBACK' || err.code === 'HOST_DISCONNECTED')
					) {
						return undefined;
					}
					throw err;
				}
			},
		}) as never);

		// --- MainThreadProgress ---
		rpc.set(MainContext.MainThreadProgress, this.createPartialActor('MainThreadProgress', {
			$startProgress: async (
				handle: number,
				options: IProgressOptionsDto,
				_extensionId?: string
			): Promise<void> => {
				this.recordCall('MainThreadProgress', '$startProgress');
				const state: WireProgressUpdate = {
					handle,
					title: typeof options?.title === 'string' ? options.title : null,
					message: null,
					increment: null,
					location: normalizeProgressLocation(options?.location),
					cancellable: Boolean(options?.cancellable),
					completed: false,
				};
				this.activeProgress.set(handle, state);
				this.emitEvent('ui/progressUpdate', { ...state });
			},
			$progressReport: (handle: number, step: IProgressStepDto): void => {
				this.recordCall('MainThreadProgress', '$progressReport');
				const existing = this.activeProgress.get(handle);
				const next: WireProgressUpdate = {
					handle,
					title: existing?.title ?? null,
					message: typeof step?.message === 'string' ? step.message : (existing?.message ?? null),
					increment: typeof step?.increment === 'number' && Number.isFinite(step.increment) ? step.increment : null,
					location: existing?.location ?? null,
					cancellable: existing?.cancellable ?? false,
					completed: false,
				};
				this.activeProgress.set(handle, next);
				this.emitEvent('ui/progressUpdate', { ...next });
			},
			$progressEnd: (handle: number): void => {
				this.recordCall('MainThreadProgress', '$progressEnd');
				const existing = this.activeProgress.get(handle);
				this.activeProgress.delete(handle);
				const completedState: WireProgressUpdate = {
					handle,
					title: existing?.title ?? null,
					message: existing?.message ?? null,
					increment: null,
					location: existing?.location ?? null,
					cancellable: existing?.cancellable ?? false,
					completed: true,
				};
				this.emitEvent('ui/progressUpdate', { ...completedState });
			},
		}) as never);

		// --- MainThreadOutputService ---
		rpc.set(MainContext.MainThreadOutputService, this.createPartialActor('MainThreadOutputService', {
			$register: async (
				label: string,
				file: UriComponents,
				_languageId: string | undefined,
				extensionId: string
			): Promise<string> => {
				this.recordCall('MainThreadOutputService', '$register');
				const extKey = typeof extensionId === 'string' && extensionId.length > 0 ? extensionId : 'unknown';
				const counter = (this.outputChannelCounters.get(extKey) ?? 0) + 1;
				this.outputChannelCounters.set(extKey, counter);
				const channelId = `extension-output-${extKey}-#${counter}-${label}`;
				const fileKey = URI.revive(file).toString();
				const rec: OutputChannelRecord = {
					channelId,
					label: typeof label === 'string' ? label : '',
					fileKey,
					isLogChannel: false,
					chunks: [],
					baseByteOffset: 0,
					totalBytes: 0,
				};
				this.outputChannelsById.set(channelId, rec);
				this.outputChannelsByFile.set(fileKey, rec);
				this.emitEvent('ui/outputChannelUpdate', {
					channelId,
					label: rec.label,
					kind: 'register',
					content: '',
				});
				return channelId;
			},
			$update: async (channelId: string, mode: number, till?: number): Promise<void> => {
				this.recordCall('MainThreadOutputService', '$update');
				const rec = this.outputChannelsById.get(channelId);
				if (!rec) {
					return;
				}
				if (mode === OUTPUT_UPDATE_CLEAR || mode === OUTPUT_UPDATE_REPLACE) {
					const cutByte = typeof till === 'number' && Number.isFinite(till) && till >= 0
						? Math.min(Math.floor(till), rec.totalBytes)
						: rec.totalBytes;
					const relativeCut = Math.max(0, cutByte - rec.baseByteOffset);
					const fullBuf = rec.chunks.length === 1 ? rec.chunks[0] : Buffer.concat(rec.chunks);
					const remainingBuf = relativeCut < fullBuf.byteLength ? fullBuf.subarray(relativeCut) : Buffer.alloc(0);
					rec.chunks = remainingBuf.byteLength > 0 ? [Buffer.from(remainingBuf)] : [];
					rec.baseByteOffset = cutByte;
					this.emitEvent('ui/outputChannelUpdate', {
						channelId: rec.channelId,
						label: rec.label,
						kind: 'clear',
						content: '',
					});
					if (remainingBuf.byteLength > 0) {
						this.emitEvent('ui/outputChannelUpdate', {
							channelId: rec.channelId,
							label: rec.label,
							kind: 'append',
							content: remainingBuf.toString('utf8'),
						});
					}
				} else if (mode === OUTPUT_UPDATE_APPEND) {
					// Content is already streamed synchronously via MainThreadLogger.$log.
				}
			},
			$reveal: async (channelId: string, _preserveFocus: boolean): Promise<void> => {
				this.recordCall('MainThreadOutputService', '$reveal');
				if (this.outputChannelsById.has(channelId)) {
					rpc.getProxy(ExtHostContext.ExtHostOutputService).$setVisibleChannel(channelId);
				}
			},
			$close: async (channelId: string): Promise<void> => {
				this.recordCall('MainThreadOutputService', '$close');
				if (this.outputChannelsById.has(channelId)) {
					rpc.getProxy(ExtHostContext.ExtHostOutputService).$setVisibleChannel(null);
				}
			},
			$dispose: async (channelId: string): Promise<void> => {
				this.recordCall('MainThreadOutputService', '$dispose');
				const rec = this.outputChannelsById.get(channelId);
				if (!rec) {
					return;
				}
				this.outputChannelsById.delete(channelId);
				this.outputChannelsByFile.delete(rec.fileKey);
				this.emitEvent('ui/outputChannelUpdate', {
					channelId: rec.channelId,
					label: rec.label,
					kind: 'dispose',
					content: null,
				});
			},
		}) as never);
	}

	private findContributedViewTitle(treeViewId: string): string | null {
		for (const ext of this.extensionDescriptions.values()) {
			const views = (ext.contributes as Record<string, unknown> | undefined)?.views;
			if (!views || typeof views !== 'object' || Array.isArray(views)) {
				continue;
			}
			for (const list of Object.values(views as Record<string, unknown>)) {
				if (!Array.isArray(list)) continue;
				for (const item of list) {
					if (
						item &&
						typeof item === 'object' &&
						(item as { id?: unknown }).id === treeViewId &&
						typeof (item as { name?: unknown }).name === 'string'
					) {
						return (item as { name: string }).name;
					}
				}
			}
		}
		return null;
	}

	private getOrCreateTreeViewRegistration(treeViewId: string): WireTreeViewRegistration {
		let reg = this.registeredTreeViews.get(treeViewId);
		if (!reg) {
			reg = {
				treeViewId,
				showCollapseAll: false,
				canSelectMany: false,
				title: this.findContributedViewTitle(treeViewId),
				description: null,
				message: null,
				badgeValue: null,
				badgeTooltip: null,
			};
			this.registeredTreeViews.set(treeViewId, reg);
		}
		return reg;
	}

	private appendOutputChannelBytes(rec: OutputChannelRecord, text: string): void {
		const buf = Buffer.from(text, 'utf8');
		rec.chunks.push(buf);
		rec.totalBytes += buf.byteLength;
		const retainedBytes = rec.totalBytes - rec.baseByteOffset;
		if (retainedBytes > MAX_OUTPUT_CHANNEL_BUFFER_BYTES) {
			const fullBuf = Buffer.concat(rec.chunks);
			const trim = fullBuf.byteLength - MAX_OUTPUT_CHANNEL_BUFFER_BYTES;
			rec.chunks = [Buffer.from(fullBuf.subarray(trim))];
			rec.baseByteOffset += trim;
		}
	}

	async initialize(params: InitializeParams): Promise<Record<string, unknown>> {
		if (this.initialized) {
			throw new BridgeCodedError('ALREADY_INITIALIZED', 'Extension host session is already initialized.');
		}

		if (typeof params.minProtocolVersion === 'number' && params.minProtocolVersion > PROTOCOL_VERSION) {
			throw new BridgeCodedError(
				'PROTOCOL_VERSION_UNSUPPORTED',
				`Client requires protocol version >= ${params.minProtocolVersion}, but bridge only supports ${PROTOCOL_VERSION}.`
			);
		}

		if (Array.isArray(params.requiredCapabilities)) {
			const missing = params.requiredCapabilities.filter(cap => !CAPABILITY_SET.has(cap));
			if (missing.length > 0) {
				throw new BridgeCodedError(
					'PROTOCOL_CAPABILITY_MISMATCH',
					`Bridge does not support required capabilities: ${missing.join(', ')}`
				);
			}
		}

		this.generation = typeof params.generation === 'number' && params.generation > 0 ? params.generation : 1;
		if (typeof params.callbackTimeoutMs === 'number' && params.callbackTimeoutMs > 0) {
			this.callbackTimeoutMs = params.callbackTimeoutMs;
		}

		const extHostScript = resolve(params.extHostScript || defaultExtHostScript);
		if (!existsSync(extHostScript)) {
			throw new BridgeCodedError('EXTHOST_NOT_FOUND', `Code OSS extension host bundle not found at ${extHostScript}`);
		}

		const manifest = existsSync(defaultManifestPath)
			? JSON.parse(readFileSync(defaultManifestPath, 'utf8'))
			: null;
		this.commit = manifest?.source?.commit ?? (globalThis as Record<string, any>)._VSCODE_PRODUCT_JSON?.commit ?? '';
		this.version = manifest?.source?.version ?? (globalThis as Record<string, any>)._VSCODE_PACKAGE_JSON?.version ?? '1.150.0';

		const baseDir = params.dataDir ? resolve(params.dataDir) : mkdtempSync(join(tmpdir(), 'awacode-exthost-run-'));
		if (!params.dataDir) {
			this.ownedTempDir = baseDir;
		} else {
			mkdirSync(baseDir, { recursive: true });
		}

		const globalStorageDir = join(baseDir, 'globalStorage');
		const workspaceStorageDir = join(baseDir, 'workspaceStorage');
		const logsDir = join(baseDir, 'logs');
		mkdirSync(globalStorageDir, { recursive: true });
		mkdirSync(workspaceStorageDir, { recursive: true });
		mkdirSync(logsDir, { recursive: true });
		this.storageFilePath = join(baseDir, 'memento-storage.json');

		const socketPath =
			process.platform === 'win32'
				? `\\\\.\\pipe\\awacode-exthost-${process.pid}-${Date.now()}`
				: join(tmpdir(), `awacode-eh-${process.pid}-${Date.now().toString(36)}.sock`);
		this.socketPath = socketPath;
		if (process.platform !== 'win32' && existsSync(socketPath)) {
			rmSync(socketPath, { force: true });
		}

		const prodPaths = Array.isArray(params.extensionPaths) ? params.extensionPaths : [];
		const devPaths = Array.isArray(params.developmentExtensionPaths) ? params.developmentExtensionPaths : [];

		const loadedProduction = prodPaths.map(p => loadExtensionDescription(p, false));
		const loadedDevelopment = devPaths.map(p => loadExtensionDescription(p, true));
		const loadedExtensions = [...loadedProduction, ...loadedDevelopment];

		const activationEventsMap: Record<string, string[]> = Object.create(null);
		for (const item of loadedExtensions) {
			const key = ExtensionIdentifier.toKey(item.description.identifier);
			if (this.extensionDescriptions.has(key)) {
				throw new BridgeCodedError(
					'DUPLICATE_EXTENSION',
					`Extension '${item.description.identifier.value}' was provided more than once.`
				);
			}
			this.extensionDescriptions.set(key, item.description);
			if (item.implicitActivationEvents.length > 0) {
				activationEventsMap[key] = item.implicitActivationEvents;
			}
		}

		const resolvedFolders: Array<{ uri: URI; name: string; index: number }> = [];
		if (Array.isArray(params.workspaceFolders) && params.workspaceFolders.length > 0) {
			params.workspaceFolders.forEach((f, idx) => {
				if (f && typeof f.uri === 'string' && f.uri.trim().length > 0) {
					const parsedUri = URI.parse(f.uri);
					resolvedFolders.push({
						uri: parsedUri,
						name: typeof f.name === 'string' && f.name.length > 0 ? f.name : `folder-${idx}`,
						index: typeof f.index === 'number' ? f.index : idx,
					});
				}
			});
		} else if (params.workspaceFolder) {
			const folderUri = URI.file(resolve(params.workspaceFolder));
			resolvedFolders.push({ uri: folderUri, name: 'workspace', index: 0 });
		}
		const hasWorkspace = resolvedFolders.length > 0;
		const developmentLocationUris =
			loadedDevelopment.length > 0
				? loadedDevelopment.map(e => e.description.extensionLocation)
				: undefined;

		const initData: IExtensionHostInitData = {
			version: this.version,
			quality: 'oss',
			commit: this.commit,
			parentPid: 0, // Controlled shutdown via MessageType.Terminate; avoids native watchdog dependency
			environment: {
				isExtensionDevelopmentDebug: false,
				appName: 'AwA.Code (Code OSS Host)',
				appHost: 'desktop',
				appRoot: URI.file(dirname(extHostScript)),
				appLanguage: 'en',
				isExtensionTelemetryLoggingOnly: true,
				appUriScheme: 'awacode',
				extensionDevelopmentLocationURI: developmentLocationUris,
				globalStorageHome: URI.file(globalStorageDir),
				workspaceStorageHome: URI.file(workspaceStorageDir),
			},
			workspace: hasWorkspace
				? {
						id: 'awacode-isolated-workspace',
						name: 'workspace',
						transient: false,
						configuration: null,
						isUntitled: false,
						mode: WorkbenchMode.Editor,
					}
				: null,
			extensions: {
				versionId: 1,
				allExtensions: loadedExtensions.map(e => e.description),
				activationEvents: activationEventsMap,
				myExtensions: loadedExtensions.map(e => e.description.identifier),
			},
			telemetryInfo: {
				sessionId: 'awacode-local-session',
				machineId: 'awacode-local-machine',
				sqmId: '',
				devDeviceId: 'awacode-local-device',
				firstSessionDate: new Date().toUTCString(),
			},
			logLevel: LogLevel.Info,
			loggers: [],
			// Non-file scheme routes ExtHostLoggerService through Code OSS's built-in IPC logger
			// (MainThreadLogger.$log) instead of native @vscode/spdlog while preserving fsPath.
			logsLocation: URI.from({ scheme: 'awacode-log', path: URI.file(logsDir).path }),
			autoStart: true,
			remote: {
				isRemote: false,
				authority: undefined,
				connectionData: null,
			},
			consoleForward: {
				includeStack: false,
				logNative: false,
			},
			uiKind: UIKind.Desktop,
		};

		const timeoutMs = params.startupTimeoutMs ?? 20000;

		await new Promise<void>((resolveReady, rejectReady) => {
			const timer = setTimeout(() => {
				rejectReady(
					new Error(
						`Timed out after ${timeoutMs}ms waiting for Code OSS ExtensionHost handshake. stderr=${this.hostStderr.join('')}`
					)
				);
			}, timeoutMs);

			const server = net.createServer(socket => {
				server.close();
				const persistent = new PersistentProtocol({ socket: new NodeSocket(socket, 'awacode-bridge') });
				this.persistentProtocol = persistent;

				let phase: 'waitReady' | 'waitInitialized' | 'running' = 'waitReady';
				const handshakeListener = persistent.onMessage(msg => {
					if (phase === 'waitReady') {
						if (!isMessageOfType(msg, MessageType.Ready)) {
							clearTimeout(timer);
							rejectReady(new Error(`Expected MessageType.Ready from extension host, got ${msg.byteLength} bytes`));
							return;
						}
						phase = 'waitInitialized';
						persistent.send(VSBuffer.fromString(JSON.stringify(initData)));
					} else if (phase === 'waitInitialized') {
						if (!isMessageOfType(msg, MessageType.Initialized)) {
							clearTimeout(timer);
							rejectReady(new Error(`Expected MessageType.Initialized from extension host, got ${msg.byteLength} bytes`));
							return;
						}
						phase = 'running';
						handshakeListener.dispose();

						const rpc = new RPCProtocol(persistent);
						this.rpc = rpc;
						this.registerMainThreadActors(rpc);

						const extHostConfig = rpc.getProxy(ExtHostContext.ExtHostConfiguration);
						const extHostWorkspace = rpc.getProxy(ExtHostContext.ExtHostWorkspace);
						const extHostExtService = rpc.getProxy(ExtHostContext.ExtHostExtensionService);

						this.extensionDefaultConfig = buildDefaultConfiguration(loadedExtensions.map(e => e.description));
						const configInitData = buildLayeredConfigurationInitData(
							this.extensionDefaultConfig,
							params.initialConfiguration
						);
						this.currentConfigInitData = configInitData;
						this.configurationDefaultKeys = [...configInitData.defaults.keys];

						void (async () => {
							try {
								extHostConfig.$initializeConfiguration(configInitData);
								extHostWorkspace.$initializeWorkspace(
									hasWorkspace
										? {
												id: 'awacode-isolated-workspace',
												name: 'workspace',
												transient: false,
												configuration: null,
												isUntitled: false,
												folders: resolvedFolders,
											}
										: null,
									WorkbenchMode.Editor,
									true
								);
								const echoLatency = await extHostExtService.$test_latency(42);
								if (echoLatency !== 42) {
									throw new Error(`Unexpected $test_latency response: ${echoLatency}`);
								}
								clearTimeout(timer);
								resolveReady();
							} catch (err) {
								clearTimeout(timer);
								rejectReady(err);
							}
						})();
					}
				});
			});

			this.server = server;
			server.on('error', err => {
				clearTimeout(timer);
				rejectReady(err);
			});

			server.listen(socketPath, () => {
				const childEnv: NodeJS.ProcessEnv = {
					PATH: process.env.PATH,
					HOME: baseDir,
					TMPDIR: baseDir,
					LANG: process.env.LANG || 'en_US.UTF-8',
					[IPCExtHostConnection.ENV_KEY]: socketPath,
				};
				const child = spawn(process.execPath, [extHostScript], {
					cwd: baseDir,
					env: childEnv,
					stdio: ['ignore', 'pipe', 'pipe'],
				});
				this.child = child;
				this.exitPromise = new Promise(resolveExit => {
					child.once('exit', (code, signal) => resolveExit({ code, signal }));
				});
				child.stdout?.on('data', chunk => this.hostStdout.push(chunk.toString('utf8')));
				child.stderr?.on('data', chunk => this.hostStderr.push(chunk.toString('utf8')));
				child.once('error', err => {
					clearTimeout(timer);
					rejectReady(err);
				});
				child.once('exit', (code, signal) => {
					if (!this.initialized && !this.isShuttingDown) {
						clearTimeout(timer);
						rejectReady(
							new Error(
								`Code OSS ExtensionHost exited prematurely during startup (code=${code}, signal=${signal}). stderr=${this.hostStderr.join('')}`
							)
						);
						return;
					}
					if (this.initialized && !this.isShuttingDown && !this.disconnected) {
						this.disconnected = true;
						const reason = `Extension host process exited unexpectedly (code=${code}, signal=${signal})`;
						this.failAllCallbacks(reason);
						this.rpc?.dispose();
						this.rpc = null;
						this.persistentProtocol?.dispose();
						this.persistentProtocol = null;
						this.emitEvent('hostDisconnected', {
							reason,
							exitCode: code,
							signal: signal ?? null,
						});
					}
				});
			});
		});

		this.initialized = true;
		return {
			protocolVersion: PROTOCOL_VERSION,
			generation: this.generation,
			capabilities: [...BRIDGE_CAPABILITIES],
			hostPid: this.child?.pid ?? null,
			bridgePid: process.pid,
			commit: this.commit,
			version: this.version,
			nodeVersion: process.versions.node,
			nodeModulesAbi: process.versions.modules,
			proxyIdentifierCount: ProxyIdentifier.count,
			extensions: loadedExtensions.map(e => ({
				id: e.description.identifier.value,
				version: e.description.version,
				isUnderDevelopment: e.description.isUnderDevelopment,
				activationEvents: e.implicitActivationEvents,
			})),
			observedMainThreadCalls: [...this.observedCalls],
			unsupportedMainThreadCalls: [...this.unsupportedCalls],
		};
	}

	private ensureConnectedRpc(): RPCProtocol {
		if (!this.initialized) {
			throw new BridgeCodedError('NOT_INITIALIZED', 'Extension host is not initialized.');
		}
		if (this.disconnected || !this.rpc) {
			throw new BridgeCodedError('HOST_DISCONNECTED', 'Extension host process is disconnected.');
		}
		return this.rpc;
	}

	async executeCommand(params: ExecuteCommandParams): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const { command, args = [] } = params;
		const extHostExt = rpc.getProxy(ExtHostContext.ExtHostExtensionService);
		const extHostCommands = rpc.getProxy(ExtHostContext.ExtHostCommands);

		if (!this.registeredCommands.has(command)) {
			await extHostExt.$activateByEvent(`onCommand:${command}`, ActivationKind.Normal);
		}
		if (!this.registeredCommands.has(command)) {
			throw new BridgeCodedError(
				'COMMAND_NOT_FOUND',
				`Command '${command}' was not registered after activation. activationErrors=${JSON.stringify(this.activationErrors)}`
			);
		}

		const result = await extHostCommands.$executeContributedCommand(command, ...args);
		return {
			command,
			result,
			registeredCommands: [...this.registeredCommands],
			activatedExtensions: Object.fromEntries(this.activatedExtensions.entries()),
		};
	}

	async syncDocumentOpen(params: SyncDocumentOpenParams): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const uri = URI.parse(params.uri);
		const key = uri.toString();
		if (this.syncedDocuments.has(key)) {
			throw new BridgeCodedError('DOCUMENT_ALREADY_OPEN', `Document '${key}' is already open in the extension host.`);
		}
		const model: IModelAddedData = {
			uri,
			versionId: params.versionId,
			lines: params.lines,
			EOL: params.eol,
			languageId: params.languageId,
			isDirty: params.isDirty,
			isReadonly: params.isReadonly ?? false,
			encoding: params.encoding ?? 'utf8',
		};

		const delta: IDocumentsAndEditorsDelta = {
			addedDocuments: [model],
		};
		const extHostDocsAndEditors = rpc.getProxy(ExtHostContext.ExtHostDocumentsAndEditors);
		await extHostDocsAndEditors.$acceptDocumentsAndEditorsDelta(delta);
		this.syncedDocuments.set(key, {
			uri,
			uriString: key,
			versionId: params.versionId,
			isDirty: Boolean(params.isDirty),
		});
		return { uri: key, versionId: params.versionId };
	}

	async syncDocumentChange(params: SyncDocumentChangeParams): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const uri = URI.parse(params.uri);
		const key = uri.toString();
		const doc = this.syncedDocuments.get(key);
		if (!doc) {
			throw new BridgeCodedError('DOCUMENT_NOT_OPEN', `Cannot sync change for unopened document '${key}'.`);
		}
		const previousDirty = doc.isDirty;
		const nextDirty = Boolean(params.isDirty);
		const event: ISerializedModelContentChangedEvent = {
			changes: params.changes,
			eol: params.eol,
			versionId: params.versionId,
			isUndoing: params.isUndoing ?? false,
			isRedoing: params.isRedoing ?? false,
			isFlush: params.isFlush ?? false,
			isEolChange: params.isEolChange ?? false,
		};
		const extHostDocs = rpc.getProxy(ExtHostContext.ExtHostDocuments);
		// Match upstream MainThreadDocuments: content change fires with the previous dirty state first,
		// followed by an independent $acceptDirtyStateChanged empty-change event only when dirty flips.
		await extHostDocs.$acceptModelChanged(uri, event, previousDirty);
		doc.versionId = params.versionId;
		if (nextDirty !== previousDirty) {
			await extHostDocs.$acceptDirtyStateChanged(uri, nextDirty);
			doc.isDirty = nextDirty;
		}
		return { uri: key, versionId: params.versionId, isDirty: doc.isDirty };
	}

	async syncDocumentClose(params: SyncDocumentCloseParams): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const uri = URI.parse(params.uri);
		const key = uri.toString();
		for (const editor of this.syncedEditors.values()) {
			if (editor.documentUri === key) {
				throw new BridgeCodedError(
					'DOCUMENT_STILL_IN_USE',
					`Cannot close document '${key}' while editor view '${editor.id}' is still published.`
				);
			}
		}
		this.syncedDocuments.delete(key);
		const extHostDocsAndEditors = rpc.getProxy(ExtHostContext.ExtHostDocumentsAndEditors);
		await extHostDocsAndEditors.$acceptDocumentsAndEditorsDelta({
			removedDocuments: [uri],
		});
		return { uri: key };
	}

	async syncDocumentSaved(params: SyncDocumentSavedParams): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const uri = URI.parse(params.uri);
		const key = uri.toString();
		const doc = this.syncedDocuments.get(key);
		if (!doc) {
			throw new BridgeCodedError('DOCUMENT_NOT_OPEN', `Cannot sync save for unopened document '${key}'.`);
		}
		const extHostDocs = rpc.getProxy(ExtHostContext.ExtHostDocuments);
		// Upstream $acceptModelSaved calls $acceptDirtyStateChanged(uri, false) then fires onDidSaveTextDocument.
		await extHostDocs.$acceptModelSaved(uri);
		doc.isDirty = false;
		if (params.isDirty) {
			await extHostDocs.$acceptDirtyStateChanged(uri, true);
			doc.isDirty = true;
		}
		return { uri: key, isDirty: doc.isDirty };
	}

	async syncDocumentsAndEditorsDelta(params: SyncDocumentsAndEditorsDeltaParams): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();

		// Validate invariants against projected next state before calling ExtHostDocumentsAndEditors.
		const nextDocs = new Map(this.syncedDocuments);
		const nextEditors = new Map(this.syncedEditors);
		const delta: IDocumentsAndEditorsDelta = {};

		if (params.removedEditors && params.removedEditors.length > 0) {
			delta.removedEditors = [...params.removedEditors];
			for (const id of params.removedEditors) {
				nextEditors.delete(id);
			}
		}

		if (params.removedDocuments && params.removedDocuments.length > 0) {
			const removedUris: URI[] = [];
			for (const rawUri of params.removedDocuments) {
				const uri = URI.parse(rawUri);
				const key = uri.toString();
				for (const editor of nextEditors.values()) {
					if (editor.documentUri === key) {
						throw new BridgeCodedError(
							'DOCUMENT_STILL_IN_USE',
							`Cannot remove document '${key}' while editor '${editor.id}' still references it.`
						);
					}
				}
				nextDocs.delete(key);
				removedUris.push(uri);
			}
			delta.removedDocuments = removedUris;
		}

		if (params.addedDocuments && params.addedDocuments.length > 0) {
			const addedModels: IModelAddedData[] = [];
			for (const item of params.addedDocuments) {
				const uri = URI.parse(item.uri);
				const key = uri.toString();
				if (nextDocs.has(key)) {
					throw new BridgeCodedError(
						'DOCUMENT_ALREADY_OPEN',
						`Document '${key}' already exists in the extension host and cannot be added twice.`
					);
				}
				const model: IModelAddedData = {
					uri,
					versionId: item.versionId,
					lines: item.lines,
					EOL: item.eol,
					languageId: item.languageId,
					isDirty: item.isDirty,
					isReadonly: item.isReadonly ?? false,
					encoding: item.encoding ?? 'utf8',
				};
				addedModels.push(model);
				nextDocs.set(key, {
					uri,
					uriString: key,
					versionId: item.versionId,
					isDirty: Boolean(item.isDirty),
				});
			}
			delta.addedDocuments = addedModels;
		}

		if (params.addedEditors && params.addedEditors.length > 0) {
			const addedEditorDtos: ITextEditorAddData[] = [];
			for (const item of params.addedEditors) {
				const docUri = URI.parse(item.documentUri);
				const docKey = docUri.toString();
				if (!nextDocs.has(docKey)) {
					throw new BridgeCodedError(
						'DOCUMENT_NOT_OPEN',
						`Cannot add editor '${item.id}' for unopened document '${docKey}'.`
					);
				}
				if (nextEditors.has(item.id)) {
					throw new BridgeCodedError(
						'EDITOR_ALREADY_OPEN',
						`Editor '${item.id}' already exists in the extension host.`
					);
				}
				const editorPosition = viewColumnToEditorGroupColumn(item.viewColumn);
				const selections =
					item.selections && item.selections.length > 0
						? item.selections
						: [{ selectionStartLineNumber: 1, selectionStartColumn: 1, positionLineNumber: 1, positionColumn: 1 }];
				const visibleRanges =
					item.visibleRanges && item.visibleRanges.length > 0
						? item.visibleRanges
						: [{ startLineNumber: 1, startColumn: 1, endLineNumber: 1, endColumn: 1 }];
				addedEditorDtos.push({
					id: item.id,
					documentUri: docUri,
					options: resolveEditorOptions(item.options),
					selections,
					visibleRanges,
					editorPosition,
				});
				nextEditors.set(item.id, {
					id: item.id,
					documentUri: docKey,
					viewColumn: item.viewColumn ?? undefined,
				});
			}
			delta.addedEditors = addedEditorDtos;
		}

		let nextActive = this.activeEditorId;
		if (params.hasNewActiveEditor) {
			const targetActive = params.newActiveEditor ?? null;
			if (targetActive !== null && !nextEditors.has(targetActive)) {
				throw new BridgeCodedError(
					'ACTIVE_EDITOR_NOT_FOUND',
					`Cannot set active editor to '${targetActive}' because it does not exist after applying delta.`
				);
			}
			delta.newActiveEditor = targetActive;
			nextActive = targetActive;
		}
		// When !params.hasNewActiveEditor, delta.newActiveEditor is intentionally omitted so focus is unchanged.

		const extHostDocsAndEditors = rpc.getProxy(ExtHostContext.ExtHostDocumentsAndEditors);
		await extHostDocsAndEditors.$acceptDocumentsAndEditorsDelta(delta);

		this.syncedDocuments.clear();
		for (const [k, v] of nextDocs) {
			this.syncedDocuments.set(k, v);
		}
		this.syncedEditors.clear();
		for (const [k, v] of nextEditors) {
			this.syncedEditors.set(k, v);
		}
		this.activeEditorId = nextActive;

		return {
			documentCount: this.syncedDocuments.size,
			editorCount: this.syncedEditors.size,
			activeEditorId: this.activeEditorId,
		};
	}

	async syncEditorProperties(params: SyncEditorPropertiesParams): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		if (!this.syncedEditors.has(params.editorId)) {
			throw new BridgeCodedError('EDITOR_NOT_FOUND', `Unknown text editor '${params.editorId}'.`);
		}

		const props: IEditorPropertiesChangeData = {
			options: params.options ? resolveEditorOptions(params.options) : null,
			selections:
				params.selections && params.selections.length > 0
					? {
							selections: params.selections.map(
								s =>
									new Selection(
										s.selectionStartLineNumber,
										s.selectionStartColumn,
										s.positionLineNumber,
										s.positionColumn
									)
							),
							source: params.selectionSource ?? undefined,
						}
					: null,
			visibleRanges: params.visibleRanges ?? null,
		};

		const extHostEditors = rpc.getProxy(ExtHostContext.ExtHostEditors);
		await extHostEditors.$acceptEditorPropertiesChanged(params.editorId, props);
		return { editorId: params.editorId };
	}

	async syncEditorPositions(params: SyncEditorPositionsParams): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const data: ITextEditorPositionData = Object.create(null);
		for (const [editorId, viewColumn] of Object.entries(params.positions ?? {})) {
			const editor = this.syncedEditors.get(editorId);
			if (!editor) {
				throw new BridgeCodedError('EDITOR_NOT_FOUND', `Unknown text editor '${editorId}'.`);
			}
			const groupCol = viewColumnToEditorGroupColumn(viewColumn);
			if (groupCol === undefined) {
				throw new BridgeCodedError('INVALID_VIEW_COLUMN', `Invalid viewColumn for editor '${editorId}'.`);
			}
			data[editorId] = groupCol;
		}

		const extHostEditors = rpc.getProxy(ExtHostContext.ExtHostEditors);
		await extHostEditors.$acceptEditorPositionData(data);

		for (const [editorId, viewColumn] of Object.entries(params.positions ?? {})) {
			const editor = this.syncedEditors.get(editorId);
			if (editor) {
				editor.viewColumn = viewColumn;
			}
		}
		return { updated: Object.keys(data) };
	}

	async quickPickItemSelected(params: { instance: number; handle: number }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const record = this.activeQuickPicks.get(params.instance);
		if (!record) {
			throw new BridgeCodedError(
				'QUICK_PICK_NOT_ACTIVE',
				`QuickPick instance ${params.instance} is not active.`
			);
		}
		if (record.itemsReceived && !record.validHandles.has(params.handle)) {
			throw new BridgeCodedError(
				'INVALID_QUICK_PICK_HANDLE',
				`QuickPick handle ${params.handle} is not valid for instance ${params.instance}.`
			);
		}
		const extHostQuickOpen = rpc.getProxy(ExtHostContext.ExtHostQuickOpen);
		await extHostQuickOpen.$onItemSelected(params.handle);
		return { instance: params.instance, handle: params.handle };
	}

	async syncConfigurationChanged(params: {
		configuration: WireConfigurationSnapshot;
		change?: WireConfigurationChange | null;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const nextData = buildLayeredConfigurationInitData(
			this.extensionDefaultConfig,
			params.configuration
		);

		const prevData = this.currentConfigInitData ?? buildLayeredConfigurationInitData(
			this.extensionDefaultConfig,
			null
		);

		const computedDiff = computeConfigurationDiff(prevData, nextData);
		let effectiveChange: IConfigurationChange;

		if (params.change && (Array.isArray(params.change.keys) || Array.isArray(params.change.overrides))) {
			const mergedKeys = new Set<string>(computedDiff.keys);
			for (const k of params.change.keys ?? []) {
				if (typeof k === 'string' && k.length > 0 && !isProtectedConfigKey(k)) {
					mergedKeys.add(k);
				}
			}
			const mergedOverrides = new Map<string, Set<string>>();
			for (const [lang, keys] of computedDiff.overrides) {
				mergedOverrides.set(lang, new Set(keys));
			}
			for (const ov of params.change.overrides ?? []) {
				if (!ov || typeof ov.languageId !== 'string' || ov.languageId.length === 0) continue;
				let set = mergedOverrides.get(ov.languageId);
				if (!set) {
					set = new Set<string>();
					mergedOverrides.set(ov.languageId, set);
				}
				for (const k of ov.keys ?? []) {
					if (typeof k === 'string' && k.length > 0 && !isProtectedConfigKey(k)) {
						set.add(k);
						mergedKeys.add(`[${ov.languageId}]`);
					}
				}
			}
			effectiveChange = {
				keys: [...mergedKeys],
				overrides: [...mergedOverrides.entries()]
					.filter(([, ks]) => ks.size > 0)
					.map(([lang, ks]) => [lang, [...ks]]),
			};
		} else {
			effectiveChange = computedDiff;
		}

		// Suppress no-op notifications so extensions never receive unrelated onDidChangeConfiguration events.
		if (effectiveChange.keys.length === 0 && effectiveChange.overrides.length === 0) {
			return { changed: false, keys: [], overrides: [] };
		}

		this.currentConfigInitData = nextData;
		this.configurationDefaultKeys = [...nextData.defaults.keys];
		const extHostConfig = rpc.getProxy(ExtHostContext.ExtHostConfiguration);
		await extHostConfig.$acceptConfigurationChanged(nextData, effectiveChange);
		return {
			changed: true,
			keys: effectiveChange.keys,
			overrides: effectiveChange.overrides.map(([languageId, keys]) => ({ languageId, keys })),
		};
	}

	async inputBoxValidate(params: { instance: number; value: string }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const record = this.activeInputBoxes.get(params.instance);
		if (!record) {
			throw new BridgeCodedError(
				'INPUT_BOX_NOT_ACTIVE',
				`InputBox instance ${params.instance} is not active.`
			);
		}
		if (!record.hasValidator) {
			return { valid: true, message: null, severity: 0 };
		}
		const extHostQuickOpen = rpc.getProxy(ExtHostContext.ExtHostQuickOpen);
		const rawResult = await extHostQuickOpen.$validateInput(typeof params.value === 'string' ? params.value : '');
		const norm = normalizeValidationMessage(rawResult);
		return {
			valid: norm.message === null,
			message: norm.message,
			severity: norm.severity,
		};
	}

	async quickInputDidChangeValue(params: { sessionId: number; value: string }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const record = this.activeQuickInputs.get(params.sessionId);
		if (!record) {
			return { ignored: true, sessionId: params.sessionId };
		}
		const nextValue = typeof params.value === 'string' ? params.value : '';
		record.state.value = nextValue;
		const extHostQuickOpen = rpc.getProxy(ExtHostContext.ExtHostQuickOpen);
		await extHostQuickOpen.$onDidChangeValue(params.sessionId, nextValue);
		return { ignored: false, sessionId: params.sessionId };
	}

	async quickInputDidAccept(params: { sessionId: number }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const record = this.activeQuickInputs.get(params.sessionId);
		if (!record) {
			return { ignored: true, sessionId: params.sessionId };
		}
		const extHostQuickOpen = rpc.getProxy(ExtHostContext.ExtHostQuickOpen);
		await extHostQuickOpen.$onDidAccept(params.sessionId);
		return { ignored: false, sessionId: params.sessionId };
	}

	async quickInputDidChangeActive(params: { sessionId: number; handles: number[] }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const record = this.activeQuickInputs.get(params.sessionId);
		if (!record) {
			return { ignored: true, sessionId: params.sessionId };
		}
		const handles = Array.isArray(params.handles) ? params.handles : [];
		for (const h of handles) {
			if (!Number.isInteger(h) || !record.validItemHandles.has(h)) {
				throw new BridgeCodedError(
					'INVALID_QUICK_INPUT_HANDLE',
					`QuickInput item handle ${String(h)} is not valid for session ${params.sessionId}.`
				);
			}
		}
		record.state.activeItemHandles = [...handles];
		const extHostQuickOpen = rpc.getProxy(ExtHostContext.ExtHostQuickOpen);
		await extHostQuickOpen.$onDidChangeActive(params.sessionId, handles);
		return { ignored: false, sessionId: params.sessionId, handles };
	}

	async quickInputDidChangeSelection(params: { sessionId: number; handles: number[] }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const record = this.activeQuickInputs.get(params.sessionId);
		if (!record) {
			return { ignored: true, sessionId: params.sessionId };
		}
		const handles = Array.isArray(params.handles) ? params.handles : [];
		if (!record.state.canSelectMany && handles.length > 1) {
			throw new BridgeCodedError(
				'INVALID_QUICK_INPUT_SELECTION',
				`QuickInput session ${params.sessionId} does not allow multi-selection.`
			);
		}
		for (const h of handles) {
			if (!Number.isInteger(h) || !record.validItemHandles.has(h)) {
				throw new BridgeCodedError(
					'INVALID_QUICK_INPUT_HANDLE',
					`QuickInput item handle ${String(h)} is not valid for session ${params.sessionId}.`
				);
			}
		}
		record.state.selectedItemHandles = [...handles];
		const extHostQuickOpen = rpc.getProxy(ExtHostContext.ExtHostQuickOpen);
		await extHostQuickOpen.$onDidChangeSelection(params.sessionId, handles);
		return { ignored: false, sessionId: params.sessionId, handles };
	}

	async quickInputDidTriggerButton(params: { sessionId: number; handle: number; checked?: boolean | null }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const record = this.activeQuickInputs.get(params.sessionId);
		if (!record) {
			return { ignored: true, sessionId: params.sessionId };
		}
		if (!Number.isInteger(params.handle) || !record.validButtonHandles.has(params.handle)) {
			throw new BridgeCodedError(
				'INVALID_QUICK_INPUT_BUTTON_HANDLE',
				`QuickInput button handle ${String(params.handle)} is not valid for session ${params.sessionId}.`
			);
		}
		const extHostQuickOpen = rpc.getProxy(ExtHostContext.ExtHostQuickOpen);
		await extHostQuickOpen.$onDidTriggerButton(
			params.sessionId,
			params.handle,
			typeof params.checked === 'boolean' ? params.checked : undefined
		);
		return { ignored: false, sessionId: params.sessionId, handle: params.handle };
	}

	async quickInputDidTriggerItemButton(params: {
		sessionId: number;
		itemHandle: number;
		buttonHandle: number;
		checked?: boolean | null;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const record = this.activeQuickInputs.get(params.sessionId);
		if (!record) {
			return { ignored: true, sessionId: params.sessionId };
		}
		const validButtons = record.validItemButtonHandles.get(params.itemHandle);
		if (!Number.isInteger(params.itemHandle) || !validButtons || !validButtons.has(params.buttonHandle)) {
			throw new BridgeCodedError(
				'INVALID_QUICK_INPUT_ITEM_BUTTON_HANDLE',
				`QuickInput item button (${String(params.itemHandle)}, ${String(params.buttonHandle)}) is not valid for session ${params.sessionId}.`
			);
		}
		const extHostQuickOpen = rpc.getProxy(ExtHostContext.ExtHostQuickOpen);
		await extHostQuickOpen.$onDidTriggerItemButton(
			params.sessionId,
			params.itemHandle,
			params.buttonHandle,
			typeof params.checked === 'boolean' ? params.checked : undefined
		);
		return { ignored: false, sessionId: params.sessionId, itemHandle: params.itemHandle, buttonHandle: params.buttonHandle };
	}

	async quickInputDidHide(params: { sessionId: number }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const record = this.activeQuickInputs.get(params.sessionId);
		if (!record) {
			return { ignored: true, sessionId: params.sessionId };
		}
		record.state.visible = false;
		const extHostQuickOpen = rpc.getProxy(ExtHostContext.ExtHostQuickOpen);
		await extHostQuickOpen.$onDidHide(params.sessionId);
		return { ignored: false, sessionId: params.sessionId };
	}

	async treeViewGetChildren(params: { treeViewId: string; parentHandle?: string | null }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const treeViewId = typeof params.treeViewId === 'string' ? params.treeViewId : '';
		if (!treeViewId) {
			throw new BridgeCodedError('INVALID_TREE_VIEW_ID', 'treeViewId is required.');
		}
		if (!this.registeredTreeViews.has(treeViewId)) {
			const extHostExt = rpc.getProxy(ExtHostContext.ExtHostExtensionService);
			await extHostExt.$activateByEvent(`onView:${treeViewId}`, ActivationKind.Normal);
		}
		const extHostTreeViews = rpc.getProxy(ExtHostContext.ExtHostTreeViews);
		const parentHandle = typeof params.parentHandle === 'string' && params.parentHandle.length > 0
			? params.parentHandle
			: undefined;
		const rawGroups = await extHostTreeViews.$getChildren(
			treeViewId,
			parentHandle ? [parentHandle] : undefined
		);
		const items: WireTreeItem[] = [];
		if (Array.isArray(rawGroups)) {
			for (const group of rawGroups) {
				if (!Array.isArray(group) || group.length <= 1) {
					continue;
				}
				for (let i = 1; i < group.length; i++) {
					const rawItem = group[i];
					if (rawItem && typeof rawItem === 'object') {
						items.push(normalizeTreeItem(rawItem as ITreeItem));
					}
				}
			}
		}
		return {
			treeViewId,
			parentHandle: parentHandle ?? null,
			items,
		};
	}

	async progressCancel(params: { handle: number }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const handle = params.handle;
		if (typeof handle !== 'number' || !Number.isInteger(handle)) {
			throw new BridgeCodedError('INVALID_PROGRESS_HANDLE', 'Numeric integer progress handle is required.');
		}
		const extHostProgress = rpc.getProxy(ExtHostContext.ExtHostProgress);
		extHostProgress.$acceptProgressCanceled(handle);
		return { handle, cancelled: true };
	}

	getDiagnostics(): Record<string, unknown> {
		return {
			protocolVersion: PROTOCOL_VERSION,
			generation: this.generation,
			capabilities: [...BRIDGE_CAPABILITIES],
			hostPid: this.child?.pid ?? null,
			disconnected: this.disconnected,
			registeredCommands: [...this.registeredCommands],
			statusBarEntryCount: this.statusBarEntries.size,
			registeredTreeViews: [...this.registeredTreeViews.keys()],
			activeProgressCount: this.activeProgress.size,
			outputChannelCount: this.outputChannelsById.size,
			syncedDocuments: [...this.syncedDocuments.values()].map(d => ({
				uri: d.uriString,
				versionId: d.versionId,
				isDirty: d.isDirty,
			})),
			syncedEditors: [...this.syncedEditors.values()],
			activeEditorId: this.activeEditorId,
			configurationDefaultKeys: [...this.configurationDefaultKeys],
			activatedExtensions: Object.fromEntries(this.activatedExtensions.entries()),
			activationErrors: this.activationErrors,
			runtimeErrors: this.runtimeErrors,
			unexpectedErrors: this.unexpectedErrors,
			rejectedWorkspaceEdits: this.rejectedWorkspaceEdits,
			observedMainThreadCalls: [...this.observedCalls],
			unsupportedMainThreadCalls: [...this.unsupportedCalls],
			startupRegistrations: [...this.startupRegistrations],
			performanceMarksReceived: this.performanceMarksReceived,
			consoleEntries: this.consoleEntries,
			hostStdout: this.hostStdout.join(''),
			hostStderr: this.hostStderr.join(''),
		};
	}

	async shutdown(): Promise<Record<string, unknown>> {
		if (this.isShuttingDown) {
			return { alreadyShuttingDown: true };
		}
		this.isShuttingDown = true;
		this.failAllCallbacks('Extension host is shutting down.');

		let exitInfo: { code: number | null; signal: NodeJS.Signals | null } = { code: null, signal: null };
		try {
			if (this.persistentProtocol) {
				this.persistentProtocol.send(createMessageOfType(MessageType.Terminate));
				await this.persistentProtocol.drain().catch(() => {});
			}
			if (this.exitPromise) {
				const timeout = new Promise<'timeout'>(r => setTimeout(() => r('timeout'), 6000));
				const winner = await Promise.race([this.exitPromise, timeout]);
				if (winner === 'timeout' && this.child && !this.child.killed) {
					this.child.kill('SIGKILL');
					exitInfo = await this.exitPromise;
				} else if (winner !== 'timeout') {
					exitInfo = winner;
				}
			}
		} finally {
			this.rpc?.dispose();
			this.rpc = null;
			this.persistentProtocol?.dispose();
			this.persistentProtocol = null;
			this.server?.close();
			this.server = null;
			if (this.socketPath && process.platform !== 'win32' && existsSync(this.socketPath)) {
				rmSync(this.socketPath, { force: true });
			}
			if (this.ownedTempDir && existsSync(this.ownedTempDir)) {
				rmSync(this.ownedTempDir, { recursive: true, force: true });
			}
		}

		return {
			extHostExitCode: exitInfo.code,
			extHostSignal: exitInfo.signal,
			activationErrors: this.activationErrors,
			runtimeErrors: this.runtimeErrors,
			unexpectedErrors: this.unexpectedErrors,
			rejectedWorkspaceEdits: this.rejectedWorkspaceEdits,
			unsupportedMainThreadCalls: this.unsupportedCalls,
			observedMainThreadCalls: [...new Set(this.observedCalls)],
		};
	}
}

const session = new CodeOssHostSession();

async function handleRequest(req: InboundRequestMessage): Promise<boolean> {
	const reqGen = typeof req.generation === 'number' ? req.generation : session.currentGeneration;
	if (session.isInitialized && typeof req.generation === 'number' && req.generation !== session.currentGeneration) {
		writeWireMessage({
			kind: 'response',
			generation: req.generation,
			id: req.id,
			ok: false,
			error: {
				code: 'STALE_GENERATION',
				message: `Request generation ${req.generation} does not match active host generation ${session.currentGeneration}.`,
			},
		});
		return false;
	}

	try {
		let result: Record<string, unknown>;
		let shouldExit = false;
		switch (req.method) {
			case 'initialize':
				result = await session.initialize((req.params ?? {}) as unknown as InitializeParams);
				break;
			case 'executeCommand':
				result = await session.executeCommand((req.params ?? {}) as unknown as ExecuteCommandParams);
				break;
			case 'syncDocumentOpen':
				result = await session.syncDocumentOpen((req.params ?? {}) as unknown as SyncDocumentOpenParams);
				break;
			case 'syncDocumentChange':
				result = await session.syncDocumentChange((req.params ?? {}) as unknown as SyncDocumentChangeParams);
				break;
			case 'syncDocumentClose':
				result = await session.syncDocumentClose((req.params ?? {}) as unknown as SyncDocumentCloseParams);
				break;
			case 'syncDocumentSaved':
				result = await session.syncDocumentSaved((req.params ?? {}) as unknown as SyncDocumentSavedParams);
				break;
			case 'syncDocumentsAndEditorsDelta':
				result = await session.syncDocumentsAndEditorsDelta(
					(req.params ?? {}) as unknown as SyncDocumentsAndEditorsDeltaParams
				);
				break;
			case 'syncEditorProperties':
				result = await session.syncEditorProperties((req.params ?? {}) as unknown as SyncEditorPropertiesParams);
				break;
			case 'syncEditorPositions':
				result = await session.syncEditorPositions((req.params ?? {}) as unknown as SyncEditorPositionsParams);
				break;
			case 'quickPickItemSelected':
				result = await session.quickPickItemSelected((req.params ?? {}) as unknown as { instance: number; handle: number });
				break;
			case 'syncConfigurationChanged':
				result = await session.syncConfigurationChanged(
					(req.params ?? {}) as unknown as {
						configuration: WireConfigurationSnapshot;
						change?: WireConfigurationChange | null;
					}
				);
				break;
			case 'inputBoxValidate':
				result = await session.inputBoxValidate((req.params ?? {}) as unknown as { instance: number; value: string });
				break;
			case 'quickInputDidChangeValue':
				result = await session.quickInputDidChangeValue((req.params ?? {}) as unknown as { sessionId: number; value: string });
				break;
			case 'quickInputDidAccept':
				result = await session.quickInputDidAccept((req.params ?? {}) as unknown as { sessionId: number });
				break;
			case 'quickInputDidChangeActive':
				result = await session.quickInputDidChangeActive((req.params ?? {}) as unknown as { sessionId: number; handles: number[] });
				break;
			case 'quickInputDidChangeSelection':
				result = await session.quickInputDidChangeSelection((req.params ?? {}) as unknown as { sessionId: number; handles: number[] });
				break;
			case 'quickInputDidTriggerButton':
				result = await session.quickInputDidTriggerButton(
					(req.params ?? {}) as unknown as { sessionId: number; handle: number; checked?: boolean | null }
				);
				break;
			case 'quickInputDidTriggerItemButton':
				result = await session.quickInputDidTriggerItemButton(
					(req.params ?? {}) as unknown as { sessionId: number; itemHandle: number; buttonHandle: number; checked?: boolean | null }
				);
				break;
			case 'quickInputDidHide':
				result = await session.quickInputDidHide((req.params ?? {}) as unknown as { sessionId: number });
				break;
			case 'treeView/getChildren':
				result = await session.treeViewGetChildren(
					(req.params ?? {}) as unknown as { treeViewId: string; parentHandle?: string | null }
				);
				break;
			case 'progress/cancel':
				result = await session.progressCancel((req.params ?? {}) as unknown as { handle: number });
				break;
			case 'getDiagnostics':
				result = session.getDiagnostics();
				break;
			case 'shutdown':
				result = await session.shutdown();
				shouldExit = true;
				break;
			default:
				writeWireMessage({
					kind: 'response',
					generation: session.isInitialized ? session.currentGeneration : reqGen,
					id: req.id,
					ok: false,
					error: { code: 'UNKNOWN_METHOD', message: `Unknown bridge method: ${req.method}` },
				});
				return false;
		}

		if (!session.isRequestCancelled(req.id)) {
			writeWireMessage({
				kind: 'response',
				generation: session.currentGeneration,
				id: req.id,
				ok: true,
				result,
			});
		}
		session.clearCancelledRequest(req.id);
		return shouldExit;
	} catch (err) {
		const code = err instanceof BridgeCodedError ? err.code : 'BRIDGE_ERROR';
		const error = err instanceof Error ? err : new Error(String(err));
		if (!session.isRequestCancelled(req.id)) {
			writeWireMessage({
				kind: 'response',
				generation: session.isInitialized ? session.currentGeneration : reqGen,
				id: req.id,
				ok: false,
				error: {
					code,
					message: error.message,
					stack: error.stack,
				},
			});
		}
		session.clearCancelledRequest(req.id);
		return false;
	}
}

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
let shuttingDown = false;

function flushStdoutAndExit(code: number): void {
	const timer = setTimeout(() => process.exit(code), 500);
	timer.unref?.();
	try {
		process.stdout.write('', () => {
			clearTimeout(timer);
			process.exit(code);
		});
	} catch {
		clearTimeout(timer);
		process.exit(code);
	}
}

rl.on('line', line => {
	const trimmed = line.trim();
	if (!trimmed) {
		return;
	}
	let msg: InboundMessage;
	try {
		msg = JSON.parse(trimmed) as InboundMessage;
	} catch (err) {
		writeWireMessage({
			kind: 'response',
			generation: session.currentGeneration,
			id: -1,
			ok: false,
			error: { code: 'INVALID_JSON', message: String(err) },
		});
		return;
	}

	if (msg.kind === 'callbackResponse') {
		session.handleCallbackResponse(msg);
		return;
	}

	if (msg.kind === 'cancel') {
		session.handleCancel(msg);
		return;
	}

	if (msg.kind === 'notification') {
		if (typeof msg.generation === 'number' && session.isInitialized && msg.generation !== session.currentGeneration) {
			return;
		}
		if (msg.method === 'progress/cancel') {
			void session.progressCancel((msg.params ?? {}) as unknown as { handle: number }).catch(() => {});
		}
		return;
	}

	if (typeof (msg as InboundRequestMessage).method !== 'string' || typeof (msg as InboundRequestMessage).id !== 'number') {
		writeWireMessage({
			kind: 'response',
			generation: session.currentGeneration,
			id: typeof (msg as InboundRequestMessage).id === 'number' ? (msg as InboundRequestMessage).id : -1,
			ok: false,
			error: { code: 'INVALID_MESSAGE', message: 'Request message must include numeric id and string method.' },
		});
		return;
	}

	void handleRequest(msg as InboundRequestMessage).then(shouldExit => {
		if (shouldExit) {
			shuttingDown = true;
			rl.close();
			flushStdoutAndExit(0);
		}
	});
});

rl.on('close', () => {
	if (!shuttingDown) {
		shuttingDown = true;
		void session.shutdown().finally(() => flushStdoutAndExit(0));
	}
});
