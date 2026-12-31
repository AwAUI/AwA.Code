// Production TypeScript compatibility bridge speaking the exact locked MIT Code OSS
// PersistentProtocol + RPCProtocol to the real Code OSS ExtensionHostProcess,
// and a versioned bidirectional NDJSON protocol (Protocol v2) over stdin/stdout to AwA.Code (.NET).

import { spawn, type ChildProcess } from 'node:child_process';
import { ChatStageB, stageBActivationEvents, stageBDevelopmentExtension } from './chat-stage-b.js';
import { DiagnosticTextTail, RecentDiagnostics } from './diagnostic-buffers.js';

declare const __AWA_CHAT_STAGE_B__: boolean;
import { closeSync, constants, existsSync, fstatSync, lstatSync, mkdirSync, mkdtempSync, openSync, readFileSync, readSync, realpathSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import * as net from 'node:net';
import { opendir } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from 'node:path';
import * as readline from 'node:readline';
import { fileURLToPath } from 'node:url';

import { watch, statSync, type FSWatcher } from 'node:fs';
import { TabInputKind, TabModelOperationKind, type IEditorTabDto, type IEditorTabGroupDto } from '@code-oss/vs/workbench/api/common/extHost.protocol.js';
import { VSBuffer } from '@code-oss/vs/base/common/buffer.js';
import { CancellationToken } from '@code-oss/vs/base/common/cancellation.js';
import { parse as parseGlob } from '@code-oss/vs/base/common/glob.js';
import type { IMarkdownString } from '@code-oss/vs/base/common/htmlContent.js';
import { removeDangerousEnvVariables, sanitizeProcessEnvironment } from '@code-oss/vs/base/common/processes.js';
import { URI, type UriComponents } from '@code-oss/vs/base/common/uri.js';
import { PersistentProtocol } from '@code-oss/vs/base/parts/ipc/common/ipc.net.js';
import { NodeSocket } from '@code-oss/vs/base/parts/ipc/node/ipc.net.js';
import type { ISingleEditOperation } from '@code-oss/vs/editor/common/core/editOperation.js';
import type { IRange } from '@code-oss/vs/editor/common/core/range.js';
import { type ISelection, Selection } from '@code-oss/vs/editor/common/core/selection.js';
import type {
	IContentDecorationRenderOptions,
	IDecorationOptions,
	IDecorationRenderOptions,
} from '@code-oss/vs/editor/common/editorCommon.js';
import type { ISerializedModelContentChangedEvent } from '@code-oss/vs/editor/common/textModelEvents.js';
import type { IAccessibilityInformation } from '@code-oss/vs/platform/accessibility/common/accessibility.js';
import type { IConfigurationChange, IConfigurationModel, IOverrides } from '@code-oss/vs/platform/configuration/common/configuration.js';
import { getDefaultValue } from '@code-oss/vs/platform/configuration/common/configurationRegistry.js';
import { ExtensionIdentifier, type IExtensionDescription, TargetPlatform } from '@code-oss/vs/platform/extensions/common/extensions.js';
import { type ILoggerOptions, LogLevel } from '@code-oss/vs/platform/log/common/log.js';
import type { IMarkerData } from '@code-oss/vs/platform/markers/common/markers.js';
import type { IPickOptions } from '@code-oss/vs/platform/quickinput/common/quickInput.js';
import type { IFileQueryBuilderOptions } from '@code-oss/vs/workbench/services/search/common/queryBuilder.js';
import { WorkbenchMode } from '@code-oss/vs/platform/workspace/common/workspace.js';
import {
	ExtHostContext,
	type IApplyEditsOptions,
	type ICodeActionListDto,
	type ICodeActionProviderMetadataDto,
	type ICodeLensListDto,
	type ICommandDto,
	type IConfigurationInitData,
	type IDocumentFilterDto,
	type IDocumentsAndEditorsDelta,
	type IEditorPropertiesChangeData,
	type IInlayHintsDto,
	type IInputBoxOptions,
	type ILocationLinkDto,
	type IMarkerChange,
	type IModelAddedData,
	type IProgressOptionsDto,
	type IProgressStepDto,
	type IResolvedTextEditorConfiguration,
	type ISuggestDataDto,
	type ISuggestResultDto,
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
import { IPCExtHostConnection, writeExtHostConnection } from '@code-oss/vs/workbench/services/extensions/common/extensionHostEnv.js';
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
	'workspaceTrust',
	'layeredConfiguration',
	'inputBox',
	'quickInputSessions',
	'statusBar',
	'treeViews',
	'webviews',
	'extensionLocalization',
	'editorTabs',
	'messages',
	'progress',
	'outputChannels',
	'diagnostics',
	'languageFeatures',
	'decorations',
	'terminalService',
	'testing',
	'debugService',
	'secretState',
	'activateByEvent',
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
const CODE_ACTION_TRIGGER_INVOKE = 1; // languages.CodeActionTriggerType.Invoke
const COMPLETION_TRIGGER_INVOKE = 0; // languages.CompletionTriggerKind.Invoke
const COMPLETION_TRIGGER_CHARACTER = 1; // languages.CompletionTriggerKind.TriggerCharacter
const SUGGEST_RESULT_COMPLETIONS = 'b'; // ISuggestResultDtoField.completions
const SUGGEST_RESULT_IS_INCOMPLETE = 'c'; // ISuggestResultDtoField.isIncomplete
const SUGGEST_DATA_LABEL = 'a'; // ISuggestDataDtoField.label
const SUGGEST_DATA_KIND = 'b'; // ISuggestDataDtoField.kind
const SUGGEST_DATA_DETAIL = 'c'; // ISuggestDataDtoField.detail
const SUGGEST_DATA_DOCUMENTATION = 'd'; // ISuggestDataDtoField.documentation
const SUGGEST_DATA_SORT_TEXT = 'e'; // ISuggestDataDtoField.sortText
const SUGGEST_DATA_FILTER_TEXT = 'f'; // ISuggestDataDtoField.filterText
const SUGGEST_DATA_PRESELECT = 'g'; // ISuggestDataDtoField.preselect
const SUGGEST_DATA_INSERT_TEXT = 'h'; // ISuggestDataDtoField.insertText
const TERMINAL_EXIT_REASON_EXTENSION = 4; // TerminalExitReason.Extension
const TEST_ID_DELIMITER = '\0'; // TestIdPathParts.Delimiter
const TEST_CAPABILITY_REFRESH = 1 << 1; // TestControllerCapability.Refresh
const TEST_PROFILE_BITSET_RUN = 1 << 1; // TestRunProfileBitset.Run
const TEST_PROFILE_BITSET_DEBUG = 1 << 2; // TestRunProfileBitset.Debug
const TEST_PROFILE_BITSET_COVERAGE = 1 << 3; // TestRunProfileBitset.Coverage
const TEST_DIFF_OP_ADD = 0; // TestDiffOpType.Add
const TEST_DIFF_OP_UPDATE = 1; // TestDiffOpType.Update
const TEST_DIFF_OP_DOCUMENT_SYNCED = 2; // TestDiffOpType.DocumentSynced
const TEST_DIFF_OP_REMOVE = 3; // TestDiffOpType.Remove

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

interface ManifestTextPatch {
	path: readonly string[];
	original: string;
	translation: string;
}

interface InitializeParams {
	chatStageBProbe?: boolean;
	uiLocale?: string;
	manifestLocalizations?: Record<string, readonly ManifestTextPatch[]>;
	extensionPaths?: string[];
	developmentExtensionPaths?: string[];
	isWorkspaceTrusted?: boolean;
	workspaceFolder?: string;
	workspaceFolders?: WireWorkspaceFolderData[];
	initialConfiguration?: WireConfigurationSnapshot | null;
	initialGitState?: Record<string, unknown> | null;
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

interface WireDiagnosticMarker {
	severity: number;
	message: string;
	startLineNumber: number;
	startColumn: number;
	endLineNumber: number;
	endColumn: number;
	code: string | null;
	codeTarget: string | null;
	source: string | null;
}

interface WireDocumentSelectorFilter {
	language: string | null;
	scheme: string | null;
	pattern: string | null;
}

interface WireSemanticTokensLegend {
	tokenTypes: string[];
	tokenModifiers: string[];
}

interface WireLanguageFeatureRegistration {
	handle: number;
	kind: string;
	selectors: WireDocumentSelectorFilter[];
	triggerCharacters: string[];
	displayName: string | null;
	supportsResolve: boolean;
	semanticTokensLegend?: WireSemanticTokensLegend | null;
}

interface WireDecorationAttachment {
	contentText: string | null;
	color: string | null;
	backgroundColor: string | null;
	margin: string | null;
}

interface WireDecorationTypeOptions {
	key: string;
	color: string | null;
	backgroundColor: string | null;
	border: string | null;
	isWholeLine: boolean;
	overviewRulerColor: string | null;
	before: WireDecorationAttachment | null;
	after: WireDecorationAttachment | null;
}

interface WireDecorationRange {
	startLineNumber: number;
	startColumn: number;
	endLineNumber: number;
	endColumn: number;
	hoverMessage: string | null;
	before: WireDecorationAttachment | null;
	after: WireDecorationAttachment | null;
}

interface ExtensionTerminalRecord {
	id: string;
	numericId: number;
	extHostTerminalId: string;
	name: string;
	cwd: string | null;
	shellPath: string | null;
	shellArgs: string[] | null;
	env: Record<string, string | null> | null;
	disposed: boolean;
}

interface WireTestItem {
	id: string;
	localId: string;
	label: string;
	parentId: string | null;
	uri: string | null;
	range: IRange | null;
	description: string | null;
	busy: boolean;
	error: string | null;
	sortText: string | null;
	tags: string[];
}

interface WireTestRunProfile {
	controllerId: string;
	profileId: number;
	label: string;
	kind: number; // 1 = Run, 2 = Debug, 3 = Coverage
	isDefault: boolean;
	tag: string | null;
	supportsContinuousRun: boolean;
}

interface TestControllerRecord {
	controllerId: string;
	label: string;
	canRefresh: boolean;
	items: Map<string, WireTestItem>;
	profiles: Map<number, WireTestRunProfile>;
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

// Local workspace file discovery for language clients that register file watchers.
async function searchWorkspaceFiles(
	workspaceFolders: readonly URI[],
	folder: URI | undefined,
	options: IFileQueryBuilderOptions<UriComponents>,
	token: CancellationToken,
): Promise<URI[]> {
	const roots = (folder ? [folder] : workspaceFolders).filter(uri => uri.scheme === 'file');
	const compile = (patterns: string | string[] | undefined) =>
		(Array.isArray(patterns) ? patterns : patterns ? [patterns] : []).map(pattern =>
			parseGlob(pattern, { ignoreCase: options.ignoreGlobCase }));
	const include = compile(options.includePattern ?? options.filePattern);
	const exclude = (options.excludePattern ?? []).map(({ uri, pattern }) => ({
		base: uri ? URI.revive(uri).fsPath : undefined,
		patterns: compile(pattern),
	}));
	const results: URI[] = [];
	const limit = Math.min(options.maxResults ?? 10000, 10000);
	let remainingEntries = 50000;
	for (const root of roots) {
		const directories = [root.fsPath];
		while (directories.length && !token.isCancellationRequested && results.length < limit && remainingEntries > 0) {
			const dir = await opendir(directories.pop()!).catch(() => undefined);
			if (!dir) continue;
			try {
				for await (const entry of dir) {
					if (token.isCancellationRequested || --remainingEntries < 0 || results.length >= limit) break;
					const path = join(entry.parentPath, entry.name);
					const rel = relative(root.fsPath, path).split(sep).join('/');
					if (exclude.some(({ base, patterns }) => {
						const name = base ? relative(base, path) : rel;
						return !isAbsolute(name) && name !== '..' && !name.startsWith(`..${sep}`)
							&& patterns.some(match => match(name.split(sep).join('/'), entry.name));
					})) continue;
					// Do not descend into symlinks or repository metadata.
					if (entry.isDirectory() && entry.name !== '.git'
						&& (entry.name !== 'node_modules' || options.disregardExcludeSettings)) directories.push(path);
					if (entry.isFile() && (!include.length || include.some(match => match(rel, entry.name)))) {
						results.push(URI.file(path));
					}
				}
			} catch { /* The directory may have changed during enumeration. */ }
		}
	}
	return token.isCancellationRequested ? [] : results;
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
					const type = Array.isArray(schemaObj.type) ? schemaObj.type[0] : schemaObj.type;
					const defaultValue = schemaObj.default === undefined
						? getDefaultValue(typeof type === 'string' ? type : undefined)
						: schemaObj.default;
					addAccumulatorValue(propertyDefaults, propKey, defaultValue);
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

function extractCommandWireForReleased(command: unknown): {
	commandId: string | null;
	commandTitle: string | null;
	commandArgumentsJson: string | null;
} {
	const wire = extractCommandWire(command);
	if (command && typeof command === 'object') {
		const c = command as { $ident?: unknown; id?: unknown };
		if (
			typeof c.$ident === 'string' &&
			c.$ident.length > 0 &&
			typeof c.id === 'string' &&
			c.id.startsWith('__vsc')
		) {
			const resolvedId = c.$ident.replace(/ \/\d+$/, '');
			return {
				commandId: resolvedId.length > 0 ? resolvedId : wire.commandId,
				commandTitle: wire.commandTitle,
				commandArgumentsJson: null,
			};
		}
	}
	return wire;
}

function normalizeDiagnosticMarker(raw: IMarkerData): WireDiagnosticMarker {
	let code: string | null = null;
	let codeTarget: string | null = null;
	const rawCode = raw?.code as unknown;
	if (typeof rawCode === 'string') {
		code = rawCode.length > 0 ? rawCode : null;
	} else if (typeof rawCode === 'number') {
		code = String(rawCode);
	} else if (rawCode && typeof rawCode === 'object') {
		const obj = rawCode as { value?: unknown; target?: unknown };
		if (typeof obj.value === 'string' || typeof obj.value === 'number') {
			code = String(obj.value);
		}
		if (obj.target && typeof obj.target === 'object') {
			try {
				codeTarget = URI.revive(obj.target as UriComponents).toString();
			} catch {
				codeTarget = null;
			}
		} else if (typeof obj.target === 'string' && obj.target.length > 0) {
			codeTarget = obj.target;
		}
	}

	const severity = typeof raw?.severity === 'number' && Number.isInteger(raw.severity) ? raw.severity : 8;
	const startLineNumber = typeof raw?.startLineNumber === 'number' && Number.isFinite(raw.startLineNumber)
		? Math.max(1, Math.floor(raw.startLineNumber))
		: 1;
	const startColumn = typeof raw?.startColumn === 'number' && Number.isFinite(raw.startColumn)
		? Math.max(1, Math.floor(raw.startColumn))
		: 1;
	const endLineNumber = typeof raw?.endLineNumber === 'number' && Number.isFinite(raw.endLineNumber)
		? Math.max(startLineNumber, Math.floor(raw.endLineNumber))
		: startLineNumber;
	const endColumn = typeof raw?.endColumn === 'number' && Number.isFinite(raw.endColumn)
		? Math.max(1, Math.floor(raw.endColumn))
		: startColumn;

	return {
		severity,
		message: typeof raw?.message === 'string' ? raw.message : String(raw?.message ?? ''),
		startLineNumber,
		startColumn,
		endLineNumber,
		endColumn,
		code,
		codeTarget,
		source: typeof raw?.source === 'string' && raw.source.length > 0 ? raw.source : null,
	};
}

function normalizeDocumentSelectors(selector: readonly IDocumentFilterDto[] | undefined): WireDocumentSelectorFilter[] {
	if (!Array.isArray(selector) || selector.length === 0) {
		return [];
	}
	const out: WireDocumentSelectorFilter[] = [];
	for (const raw of selector) {
		if (!raw || typeof raw !== 'object') {
			continue;
		}
		const language = typeof raw.language === 'string' && raw.language.length > 0 ? raw.language : null;
		const scheme = typeof raw.scheme === 'string' && raw.scheme.length > 0 ? raw.scheme : null;
		let pattern: string | null = null;
		if (typeof raw.pattern === 'string' && raw.pattern.length > 0) {
			pattern = raw.pattern;
		} else if (raw.pattern && typeof raw.pattern === 'object') {
			const pat = (raw.pattern as { pattern?: unknown }).pattern;
			if (typeof pat === 'string' && pat.length > 0) {
				pattern = pat;
			}
		}
		out.push({ language, scheme, pattern });
	}
	return out;
}

function normalizeDecorationAttachment(raw: IContentDecorationRenderOptions | undefined): WireDecorationAttachment | null {
	if (!raw || typeof raw !== 'object') {
		return null;
	}
	const contentText = typeof raw.contentText === 'string' ? raw.contentText : null;
	const color = extractThemeOrColorString(raw.color);
	const backgroundColor = extractThemeOrColorString(raw.backgroundColor);
	const margin = typeof raw.margin === 'string' && raw.margin.length > 0 ? raw.margin : null;
	if (contentText === null && color === null && backgroundColor === null && margin === null) {
		return null;
	}
	return { contentText, color, backgroundColor, margin };
}

function extractDecorationHoverMessage(hoverMessage: unknown): string | null {
	if (hoverMessage === null || hoverMessage === undefined) {
		return null;
	}
	if (Array.isArray(hoverMessage)) {
		const parts: string[] = [];
		for (const item of hoverMessage) {
			const text = extractMarkdownOrString(item);
			if (text && text.length > 0) {
				parts.push(text);
			}
		}
		return parts.length > 0 ? parts.join('\n\n') : null;
	}
	const text = extractMarkdownOrString(hoverMessage);
	return text && text.length > 0 ? text : null;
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

// The desktop computes the display-only patch list; the bridge does not re-resolve package.nls files.
function applyManifestTextPatches(manifest: Record<string, unknown>, patches: readonly ManifestTextPatch[] | undefined): void {
	if (!Array.isArray(patches)) return;
	for (const patch of patches) {
		if (!patch || !Array.isArray(patch.path) || patch.path.length === 0 || patch.path.length > 8 ||
			typeof patch.original !== 'string' || typeof patch.translation !== 'string' ||
			patch.path.some((part: unknown) => typeof part !== 'string' || part === '__proto__' || part === 'constructor' || part === 'prototype')) continue;
		let parent: unknown = manifest;
		for (const segment of patch.path.slice(0, -1)) {
			parent = parent && typeof parent === 'object' && Object.hasOwn(parent, segment)
				? (parent as Record<string, unknown>)[segment] : undefined;
		}
		const last = patch.path[patch.path.length - 1];
		if (parent && typeof parent === 'object' && Object.hasOwn(parent, last)) {
			const record = parent as Record<string, unknown>;
			if (record[last] === patch.original) record[last] = patch.translation;
		}
	}
}

const MAX_LOCALIZATION_BUNDLE_BYTES = 2 * 1024 * 1024;
type RegisteredLocalizationBundle = { root: string; segments: readonly string[] };

function registerLocalizationBundle(
	extension: IExtensionDescription, language: string, bundles: Map<string, RegisteredLocalizationBundle>
): void {
	const directory = extension.l10n;
	if (language === 'en' || typeof directory !== 'string' || !directory || directory.length > 512 ||
		directory.startsWith('/') || /[\\:\x00-\x1f]/.test(directory)) return;
	const segments = directory.split('/').filter(part => part && part !== '.');
	if (segments.some(part => part === '..')) return;
	segments.push(`bundle.l10n.${language}.json`);
	const uri = URI.joinPath(extension.extensionLocation, ...segments);
	bundles.set(uri.path, { root: extension.extensionLocation.fsPath, segments });
}

function readRegisteredLocalizationBundle(bundle: RegisteredLocalizationBundle): string {
	// Never read the path supplied by a caller. Walk the registered recipe under its own extension root.
	if (lstatSync(bundle.root).isSymbolicLink()) throw new Error('Invalid extension root.');
	const root = realpathSync(bundle.root);
	let path = root;
	for (let i = 0; i < bundle.segments.length; i++) {
		path = join(path, bundle.segments[i]);
		const info = lstatSync(path);
		if (info.isSymbolicLink() || !(i + 1 === bundle.segments.length ? info.isFile() : info.isDirectory()))
			throw new Error('Invalid localization bundle path.');
	}
	const contained = relative(root, realpathSync(path));
	if (!contained || contained === '..' || contained.startsWith(`..${sep}`) || isAbsolute(contained))
		throw new Error('Localization bundle is outside the extension.');

	const fd = openSync(path, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
	try {
		const stat = fstatSync(fd);
		if (!stat.isFile() || stat.size <= 0 || stat.size > MAX_LOCALIZATION_BUNDLE_BYTES)
			throw new Error('Invalid localization bundle size.');
		const bytes = Buffer.alloc(stat.size + 1);
		let read = 0;
		while (read < bytes.length) {
			const count = readSync(fd, bytes, read, bytes.length - read, read);
			if (count === 0) break;
			read += count;
		}
		if (read !== stat.size) throw new Error('Localization bundle changed while reading.');
		const value = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes.subarray(0, read)));
		if (!value || typeof value !== 'object' || Array.isArray(value)) throw new Error('Expected a localization object.');
		const strings: Record<string, string> = Object.create(null);
		for (const [key, message] of Object.entries(value)) {
			if (typeof message === 'string' && message.trim().length > 0) strings[key] = message;
		}
		return JSON.stringify(strings);
	} finally { closeSync(fd); }
}

function loadExtensionDescription(
	extDir: string,
	isUnderDevelopment: boolean,
	patches?: readonly ManifestTextPatch[]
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

	applyManifestTextPatches(raw, patches);
	const id = `${raw.publisher}.${raw.name}`;
	const identifier = new ExtensionIdentifier(id);

	const activationEvents: string[] = Array.isArray(raw.activationEvents) ? [...raw.activationEvents] : [];
	if (Array.isArray(raw.contributes?.languages)) {
		for (const language of raw.contributes.languages) {
			if (typeof language?.id === 'string' && language.id && typeof language.configuration === 'string' && language.configuration) {
				const event = `onLanguage:${language.id}`;
				if (!activationEvents.includes(event)) activationEvents.push(event);
			}
		}
	}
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

interface WireEditorTab {
	customResource?: string;
	id: string; label: string; active: boolean; pinned: boolean; preview: boolean; dirty: boolean;
	uri?: string; viewType?: string; original?: string; modified?: string;
}
interface WireEditorGroup { id: number; active: boolean; tabs: WireEditorTab[] }

type WebviewOptions = { enableScripts?: boolean; localResourceRoots?: readonly UriComponents[] };
type WebviewOwner = { id: { value: string }; location: UriComponents };
type WebviewProvider = { extension: WebviewOwner; options: { retainContextWhenHidden?: boolean; serializeBuffersForPostMessage?: boolean } };
type WebviewAction = {
	handle: string; action: string; viewType?: string; title?: string; state?: unknown;
	active?: boolean; visible?: boolean; position?: number; message?: string; buffers?: string[];
	sequence?: number; delivered?: boolean;
};

class CodeOssHostSession {
	private chatStageB: ChatStageB | undefined;
	// `inflight` counts posts awaiting a desktop receipt. The limit is per webview: one slow or hidden view must not
	// make postMessage fail for every other view. The desktop queues up to the same number per view until ready.
	private readonly webviews = new Map<string, { viewType: string; sidebar: boolean; inflight: number }>();
	private readonly watchers = new Map<number, FSWatcher>();
	private tabGroups: IEditorTabGroupDto[] = [];
	// Keep workbench transport keys separate from virtual provider URIs, which may
	// contain schemes System.Uri cannot represent. The modified side is the editor.
	private readonly modifiedUris = new Map<string, URI>();

	// Apply granular operations for tab events. The full model only emits group changes.
	syncEditorTabs(groups: WireEditorGroup[]): void {
		const api = this.ensureConnectedRpc().getProxy(ExtHostContext.ExtHostEditorTabs);
		if (!groups.some(g => g.active)) return;
		const next: IEditorTabGroupDto[] = groups.map((group, viewColumn) => ({
			groupId: group.id, viewColumn, isActive: group.active,
			tabs: group.tabs.map((tab): IEditorTabDto => ({
				id: tab.id, label: tab.label, isActive: tab.active, isPinned: tab.pinned, isPreview: tab.preview, isDirty: tab.dirty,
				input: tab.original && tab.modified ? { kind: TabInputKind.TextDiffInput, original: URI.parse(tab.original), modified: URI.parse(tab.modified) }
					: tab.viewType && tab.customResource && this.chatStageB ? { kind: TabInputKind.CustomEditorInput, viewType: tab.viewType, uri: URI.parse(tab.customResource, true) }
					: tab.viewType ? { kind: TabInputKind.WebviewEditorInput, viewType: tab.viewType }
					: tab.uri ? { kind: TabInputKind.TextInput, uri: URI.parse(tab.uri) } : { kind: TabInputKind.UnknownInput },
			})),
		}));
		if (JSON.stringify(this.tabGroups) === JSON.stringify(next)) return;
		this.modifiedUris.clear();
		for (const group of groups) {
			for (const tab of group.tabs) {
				if (!tab.uri || !tab.modified) continue;
				const resource = URI.parse(tab.modified);
				if (resource.scheme !== 'file') this.modifiedUris.set(URI.parse(tab.uri).toString(), resource);
			}
		}
		for (const old of this.tabGroups) {
			const target = next.find(g => g.groupId === old.groupId);
			for (let i = old.tabs.length - 1; i >= 0; --i) {
				if (!target?.tabs.some(t => t.id === old.tabs[i].id)) {
					api.$acceptTabOperation({ kind: TabModelOperationKind.TAB_CLOSE, groupId: old.groupId, index: i, tabDto: old.tabs[i] });
				}
			}
		}
		const previousIds = new Set(this.tabGroups.flatMap(g => g.tabs.map(t => t.id)));
		// Publish the active group before letting extensions observe newly opened tabs.
		api.$acceptEditorTabModel(next.map(group => ({ ...group, tabs: group.tabs.filter(t => previousIds.has(t.id)) })));
		for (const group of next) {
			group.tabs.forEach((tabDto, index) => {
				const old = this.tabGroups.find(g => g.groupId === group.groupId)?.tabs.find(t => t.id === tabDto.id);
				if (old && JSON.stringify(old) === JSON.stringify(tabDto)) return;
				api.$acceptTabOperation({ kind: previousIds.has(tabDto.id) ? TabModelOperationKind.TAB_UPDATE : TabModelOperationKind.TAB_OPEN,
					groupId: group.groupId, index, tabDto });
			});
		}
		this.tabGroups = next;
	}

	private async diffResource(resource: UriComponents) {
		const uri = URI.revive(resource);
		if (uri.scheme === 'file') return { uri: uri.toString(), scheme: uri.scheme };
		const text = await this.readVirtualText(uri);
		return { uri: uri.toString(), scheme: uri.scheme, text };
	}

	private async readVirtualText(uri: URI): Promise<string> {
		const rpc = this.ensureConnectedRpc();
		const provider = this.textProviders.get(uri.scheme);
		if (provider !== undefined) {
			const value = await rpc.getProxy(ExtHostContext.ExtHostDocumentContentProviders).$provideTextDocumentContent(provider, uri);
			if (typeof value === 'string') return value;
		}
		if (!this.fileProviders.has(uri.scheme)) {
			await rpc.getProxy(ExtHostContext.ExtHostExtensionService).$activateByEvent('onFileSystem:' + uri.scheme, ActivationKind.Normal);
		}
		const handle = this.fileProviders.get(uri.scheme);
		if (handle === undefined) throw new Error('No text or filesystem provider: ' + uri.scheme);
		const bytes = await rpc.getProxy(ExtHostContext.ExtHostFileSystem).$readFile(handle, uri);
		return bytes.toString();
	}

	private readonly textProviders = new Map<string, number>();
	private readonly fileProviders = new Map<string, number>();
	private readonly uriHandlers = new Map<number, string>();
	private readonly webviewProviders = new Map<string, WebviewProvider>();
	private readonly panelSerializers = new Set<string>();
	private readonly webviewReceipts = new Map<number, { handle: string; finish: (ok: boolean) => void }>();
	private webviewSequence = 0;

	private webviewEvent(handle: string, action: string, data: Record<string, unknown> = {}) {
		if (this.webviews.has(handle)) this.emitEvent('ui/webview', { handle, action, ...data });
	}

	private webviewOptions(options: WebviewOptions) {
		const roots = (options.localResourceRoots ?? []).filter(uri => uri.scheme === 'file' && !uri.authority);
		return { scripts: !!options.enableScripts, roots: roots.map(uri => URI.revive(uri).fsPath) };
	}

	private static readonly maxInflightPostsPerWebview = 128;

	private postToWebview(handle: string, message: string, buffers: VSBuffer[]): Promise<boolean> {
		const view = this.webviews.get(handle);
		if (!view || view.inflight >= CodeOssHostSession.maxInflightPostsPerWebview) return Promise.resolve(false);
		const sequence = ++this.webviewSequence;
		view.inflight++;
		return new Promise(resolve => {
			const finish = (ok: boolean) => {
				clearTimeout(timeout);
				// Idempotent: a receipt, timeout, dispose and shutdown can all race to finish the same post.
				if (!this.webviewReceipts.delete(sequence)) return;
				view.inflight--;
				resolve(ok);
			};
			const timeout = setTimeout(() => finish(false), 10000);
			timeout.unref();
			this.webviewReceipts.set(sequence, { handle, finish });
			this.webviewEvent(handle, 'post', { sequence, message, buffers: buffers.map(b => Buffer.from(b.buffer.buffer, b.buffer.byteOffset, b.buffer.byteLength).toString('base64')) });
		});
	}

	/** Drops bridge state for a handle and settles its pending posts as undelivered. */
	private forgetWebview(handle: string) {
		this.webviews.delete(handle);
		for (const [, receipt] of [...this.webviewReceipts]) if (receipt.handle === handle) receipt.finish(false);
	}

	/**
	 * Disposal started by the extension. Settle it here instead of waiting for the desktop to echo `dispose`:
	 * a dropped echo (e.g. a stale host generation) would otherwise leak the entry and leave posts pending until timeout.
	 */
	private disposeWebviewFromExtension(handle: string) {
		const current = this.webviews.get(handle);
		if (!current) return;
		this.webviewEvent(handle, 'dispose');
		this.forgetWebview(handle);
		const rpc = this.rpc;
		if (!rpc) return;
		// The ext host only forgets the panel/view (its handle maps) when the main thread reports the disposal.
		if (current.sidebar) rpc.getProxy(ExtHostContext.ExtHostWebviewViews).$disposeWebviewView(handle);
		else void this.disposeEditorPanel(rpc, handle).catch(() => undefined);
	}

	private async disposeEditorPanel(rpc: RPCProtocol, handle: string) {
		const dispose = () => rpc.getProxy(ExtHostContext.ExtHostWebviewPanels).$onDidDisposeWebviewPanel(handle);
		if (__AWA_CHAT_STAGE_B__ && this.chatStageB) await this.chatStageB.release(handle, dispose);
		else await dispose();
	}

	async chatStageBRequest(params: { action?: string; type?: string; uri?: string; knownRevision?: number }) {
		if (!__AWA_CHAT_STAGE_B__ || !this.chatStageB) throw new Error('Chat stage B is only enabled in the isolated probe');
		const type = params.type ?? '';
		switch (params.action) {
			case 'types': return { types: this.chatStageB.types() };
			case 'refresh': return this.chatStageB.list(type, true, params.knownRevision);
			case 'list': return this.chatStageB.list(type, false, params.knownRevision);
			case 'new': return this.chatStageB.create(type);
			case 'resolve': return this.chatStageB.resolve(type, params.uri ?? '');
			case 'open': return this.chatStageB.openSession(type, params.uri ?? '');
			default: throw new Error('Unknown chat stage B probe request');
		}
	}

	async webviewAction(p: WebviewAction): Promise<void> {
		const rpc = this.ensureConnectedRpc();
		const { handle, action } = p;
		if (action === 'receipt') {
			const pending = this.webviewReceipts.get(p.sequence!);
			if (pending?.handle === handle) pending.finish(!!p.delivered);
			return;
		}
		if (action === 'resolve' && p.viewType) {
			const viewType = p.viewType;
			if (!this.webviewProviders.has(viewType)) {
				await rpc.getProxy(ExtHostContext.ExtHostExtensionService).$activateByEvent('onView:' + viewType, ActivationKind.Normal);
			}
			const provider = this.webviewProviders.get(viewType);
			if (!provider || this.webviews.has(handle)) throw new Error('No available WebviewView provider for ' + viewType);
			this.webviews.set(handle, { viewType, sidebar: true, inflight: 0 });
			this.webviewEvent(handle, 'view', { viewType, title: p.title, extensionId: provider.extension.id.value, ...provider.options });
			try {
				await rpc.getProxy(ExtHostContext.ExtHostWebviewViews).$resolveWebviewView(handle, viewType, p.title, p.state, CancellationToken.None);
			} catch (error) {
				this.webviewEvent(handle, 'dispose');
				this.webviews.delete(handle);
				throw error;
			}
			return;
		}
		const current = this.webviews.get(handle);
		if (!current) return;
		switch (action) {
			case 'message': {
				const buffers = (p.buffers ?? []).map(b => VSBuffer.wrap(Buffer.from(b, 'base64')));
				rpc.getProxy(ExtHostContext.ExtHostWebviews).$onMessage(handle, p.message!, new SerializableObjectWithBuffers(buffers));
				break;
			}
			case 'visibility':
				if (current.sidebar) rpc.getProxy(ExtHostContext.ExtHostWebviewViews).$onDidChangeWebviewViewVisibility(handle, !!p.visible);
				else rpc.getProxy(ExtHostContext.ExtHostWebviewPanels).$onDidChangeWebviewPanelViewStates({
					[handle]: { active: !!p.active, visible: !!p.visible, position: p.position ?? 0 },
				});
				break;
			case 'dispose':
				this.forgetWebview(handle);
				if (current.sidebar) rpc.getProxy(ExtHostContext.ExtHostWebviewViews).$disposeWebviewView(handle);
				else await this.disposeEditorPanel(rpc, handle);
				break;
			default: throw new Error('Unknown Webview action: ' + action);
		}
	}

	private server: net.Server | null = null;
	private child: ChildProcess | null = null;
	private persistentProtocol: PersistentProtocol | null = null;
	private rpc: RPCProtocol | null = null;
	private ownedTempDir: string | null = null;
	private socketPath: string | null = null;

	private chatStageBRequested = false;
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
	private readonly languageFeatureRegistrations = new Map<number, WireLanguageFeatureRegistration>();
	private readonly decorationTypes = new Map<string, WireDecorationTypeOptions>();
	private nextTerminalId = 1;
	private readonly terminalsByNumericId = new Map<number, ExtensionTerminalRecord>();
	private readonly terminalNumericIdByExtHostId = new Map<string, number>();
	private nextTestRunId = 1;
	private readonly testControllers = new Map<string, TestControllerRecord>();
	private readonly pendingTestMessages = new Map<string, string>();
	private readonly registeredDebugTypes = new Set<string>();
	private readonly debugConfigProviders = new Map<number, { type: string; triggerKind: number; hasProvide: boolean; hasResolve: boolean; hasResolve2: boolean }>();
	private readonly debugAdapterFactories = new Map<number, { type: string }>();
	private readonly cancelledRequests = new Set<number>();

	private readonly registeredCommands = new Set<string>();
	private gitState: Record<string, unknown> | null = null;
	private readonly activatedExtensions = new Map<string, { activationCount: number; lastReason: unknown }>();
	private workspaceFolderUris: readonly URI[] = [];
	private readonly pendingLanguageActivationEvents = new Set<string>();
	private readonly activationErrors = new RecentDiagnostics<{ extensionId: string; error: unknown }>(128);
	private readonly runtimeErrors = new RecentDiagnostics<{ extensionId: string; error: unknown }>(128);
	private readonly unexpectedErrors = new RecentDiagnostics(128);
	private readonly observedCalls: string[] = [];
	private readonly observedMethodsByActor = new Map<string, Set<string>>();
	private readonly unsupportedCalls = new Set<string>();
	private readonly rejectedWorkspaceEdits = new RecentDiagnostics<{ reason: string; detail?: unknown }>(128);
	private readonly startupRegistrations = new RecentDiagnostics<{ actor: string; method: string; detail?: unknown }>(256);
	private readonly consoleEntries = new RecentDiagnostics(256);
	private readonly hostStderr = new DiagnosticTextTail();
	private readonly hostStdout = new DiagnosticTextTail();
	private readonly storageGlobal = new Map<string, Record<string, unknown>>();
	private readonly storageWorkspace = new Map<string, Record<string, unknown>>();
	private readonly secretStorage = new Map<string, Map<string, string>>();
	private readonly syncedDocuments = new Map<string, SyncedDocumentRecord>();
	private readonly syncedEditors = new Map<string, SyncedEditorRecord>();
	private activeEditorId: string | null = null;
	private readonly extensionDescriptions = new Map<string, IExtensionDescription>();
	private readonly localizationBundles = new Map<string, RegisteredLocalizationBundle>();
	private extensionDefaultConfig: ExtensionDefaultConfigurationParts = {
		propertyDefaults: createConfigModelAccumulator(),
		configurationDefaults: createConfigModelAccumulator(),
		scopes: new Map<string, number>(),
	};
	private currentConfigInitData: IConfigurationInitData | null = null;
	private configurationDefaultKeys: string[] = [];
	private storageFilePath: string | null = null;
	private secretStorageFilePath: string | null = null;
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
		let methods = this.observedMethodsByActor.get(actor);
		if (methods?.has(method) || this.observedCalls.length >= 2048) return;
		if (!methods) this.observedMethodsByActor.set(actor, methods = new Set());
		methods.add(method);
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

	private loadStorage(): void {
		if (!this.storageFilePath || !existsSync(this.storageFilePath)) {
			return;
		}
		try {
			const parsed = JSON.parse(readFileSync(this.storageFilePath, 'utf8')) as {
				global?: Record<string, Record<string, unknown>>;
				workspace?: Record<string, Record<string, unknown>>;
			};
			if (parsed && typeof parsed === 'object') {
				if (parsed.global && typeof parsed.global === 'object') {
					for (const [k, v] of Object.entries(parsed.global)) {
						if (v && typeof v === 'object') this.storageGlobal.set(k, v);
					}
				}
				if (parsed.workspace && typeof parsed.workspace === 'object') {
					for (const [k, v] of Object.entries(parsed.workspace)) {
						if (v && typeof v === 'object') this.storageWorkspace.set(k, v);
					}
				}
			}
		} catch {
			// Ignore malformed persisted memento file and start clean.
		}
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

	private loadSecretStorage(): void {
		if (!this.secretStorageFilePath || !existsSync(this.secretStorageFilePath)) {
			return;
		}
		try {
			const parsed = JSON.parse(readFileSync(this.secretStorageFilePath, 'utf8')) as {
				secrets?: Record<string, Record<string, unknown>>;
			};
			if (parsed && typeof parsed === 'object' && parsed.secrets && typeof parsed.secrets === 'object') {
				for (const [rawExtId, entries] of Object.entries(parsed.secrets)) {
					if (!entries || typeof entries !== 'object') continue;
					const extKey = ExtensionIdentifier.toKey(rawExtId);
					const map = new Map<string, string>();
					for (const [k, v] of Object.entries(entries)) {
						if (typeof v === 'string') map.set(k, v);
					}
					if (map.size > 0) this.secretStorage.set(extKey, map);
				}
			}
		} catch {
			// Ignore malformed secret storage file and start with empty store.
		}
	}

	private persistSecretStorage(): void {
		if (!this.secretStorageFilePath) {
			return;
		}
		const secrets: Record<string, Record<string, string>> = Object.create(null);
		for (const [extId, entries] of this.secretStorage.entries()) {
			if (entries.size === 0) continue;
			const record: Record<string, string> = Object.create(null);
			for (const [k, v] of entries.entries()) {
				record[k] = v;
			}
			secrets[extId] = record;
		}
		const tmpPath = `${this.secretStorageFilePath}.${process.pid}.${Date.now()}.tmp`;
		const serialized = JSON.stringify({ version: 1, secrets }, null, 2);
		writeFileSync(tmpPath, serialized, { encoding: 'utf8', mode: 0o600 });
		renameSync(tmpPath, this.secretStorageFilePath);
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
					if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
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

		if (__AWA_CHAT_STAGE_B__ && this.chatStageBRequested) {
			const chat = new ChatStageB(rpc, this.extensionDescriptions.values(), {
				event: (method, value) => this.emitEvent(method, value),
				showEditor: (handle, value) => {
					this.webviews.set(handle, { viewType: String(value.viewType), sidebar: false, inflight: 0 });
					this.webviewEvent(handle, 'custom', value);
				},
				revealEditor: (handle, preserveFocus) => this.webviewEvent(handle, 'reveal', { preserveFocus }),
				closeEditor: async handle => {
					this.webviewEvent(handle, 'dispose');
					this.forgetWebview(handle);
					await this.disposeEditorPanel(rpc, handle);
				},
				runCommand: command => this.executeCommand({ command }),
			});
			this.chatStageB = chat;
			rpc.set(MainContext.MainThreadChatSessions, this.createPartialActor('MainThreadChatSessions', chat.sessionsActor) as never);
			rpc.set(MainContext.MainThreadCustomEditors, this.createPartialActor('MainThreadCustomEditors', chat.editorsActor) as never);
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
				if (added && !id.startsWith('_awacode.git.')) {
					this.emitEvent('commandRegistered', { command: id });
				}
			},
			$unregisterCommand: (id: string) => {
				this.recordCall('MainThreadCommands', '$unregisterCommand');
				const removed = this.registeredCommands.delete(id);
				if (removed && !id.startsWith('_awacode.git.')) {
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
				if (id === '_awacode.git.getState') {
					return this.gitState as T;
				}
				if (id === '_awacode.git.setInputBox') {
					const rootPath = typeof args[0] === 'string' ? args[0] : '';
					const value = typeof args[1] === 'string' ? args[1] : '';
					if (this.gitState && Array.isArray(this.gitState.repositories)) {
						for (const repo of this.gitState.repositories as Array<Record<string, unknown>>) {
							if (typeof repo?.rootPath === 'string' && repo.rootPath.toLowerCase() === rootPath.toLowerCase()) {
								repo.inputBoxValue = value;
							}
						}
					}
					try {
						await this.invokeHostCallback('gitSetInputBox', { rootPath, value });
					} catch (err) {
						if (!(err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK')) {
							throw err;
						}
					}
					return undefined;
				}
				if (id === '_awacode.git.executeAction') {
					const payload = (args[0] && typeof args[0] === 'object' ? args[0] : {}) as Record<string, unknown>;
					try {
						const res = await this.invokeHostCallback<Record<string, unknown>>('gitExecuteAction', payload);
						if (res && res.updatedState && typeof res.updatedState === 'object') {
							this.gitState = res.updatedState as Record<string, unknown>;
						}
						return res as T;
					} catch (err) {
						if (err instanceof HostCallbackError && err.code === 'UNSUPPORTED_HOST_CALLBACK') {
							return { handled: false, succeeded: false } as T;
						}
						throw err;
					}
				}
				if (__AWA_CHAT_STAGE_B__ && this.chatStageB && (id === '_workbench.openWith' || id === 'vscode.openWith') && typeof args[1] === 'string') {
					const uri = typeof args[0] === 'string' ? URI.parse(args[0], true) : URI.revive(args[0] as UriComponents);
					if (uri && this.chatStageB.canOpen(uri, args[1])) {
						const wire = args[2];
						const opts = (Array.isArray(wire) ? wire[1] : wire) as { viewColumn?: number; preserveFocus?: boolean } | undefined;
						const column = Array.isArray(wire) ? wire[0] : (typeof wire === 'number' ? wire : opts?.viewColumn ?? 1) - 1;
						await this.chatStageB.open(uri, args[1], undefined, !!opts?.preserveFocus, typeof column === 'number' && column >= 0 ? column : 0);
						return undefined;
					}
				}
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
					if (id === '_workbench.diff' || id === 'vscode.diff') {
						const [original, modified] = await Promise.all([
							this.diffResource(args[0] as UriComponents), this.diffResource(args[1] as UriComponents),
						]);
						args = [original, modified, args[2], args[3]];
						id = 'vscode.diff';
					}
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

		// --- MainThreadSecretState (extension context.secrets persistent key/value store) ---
		rpc.set(MainContext.MainThreadSecretState, this.createPartialActor('MainThreadSecretState', {
			$getPassword: async (extensionId: string, key: string): Promise<string | undefined> => {
				this.recordCall('MainThreadSecretState', '$getPassword');
				const extKey = ExtensionIdentifier.toKey(String(extensionId ?? ''));
				return this.secretStorage.get(extKey)?.get(String(key ?? ''));
			},
			$setPassword: async (extensionId: string, key: string, value: string): Promise<void> => {
				this.recordCall('MainThreadSecretState', '$setPassword');
				const extKey = ExtensionIdentifier.toKey(String(extensionId ?? ''));
				const secretKey = String(key ?? '');
				let entries = this.secretStorage.get(extKey);
				if (!entries) {
					entries = new Map<string, string>();
					this.secretStorage.set(extKey, entries);
				}
				entries.set(secretKey, String(value ?? ''));
				this.persistSecretStorage();
				if (!this.disconnected) {
					void rpc.getProxy(ExtHostContext.ExtHostSecretState)
						.$onDidChangePassword({ extensionId, key: secretKey })
						.catch(() => { /* ignore disconnect race */ });
				}
			},
			$deletePassword: async (extensionId: string, key: string): Promise<void> => {
				this.recordCall('MainThreadSecretState', '$deletePassword');
				const extKey = ExtensionIdentifier.toKey(String(extensionId ?? ''));
				const secretKey = String(key ?? '');
				const entries = this.secretStorage.get(extKey);
				const removed = entries?.delete(secretKey) ?? false;
				if (entries && entries.size === 0) {
					this.secretStorage.delete(extKey);
				}
				if (removed) {
					this.persistSecretStorage();
					if (!this.disconnected) {
						void rpc.getProxy(ExtHostContext.ExtHostSecretState)
							.$onDidChangePassword({ extensionId, key: secretKey })
							.catch(() => { /* ignore disconnect race */ });
					}
				}
			},
			$getKeys: async (extensionId: string): Promise<string[]> => {
				this.recordCall('MainThreadSecretState', '$getKeys');
				const extKey = ExtensionIdentifier.toKey(String(extensionId ?? ''));
				const entries = this.secretStorage.get(extKey);
				return entries ? [...entries.keys()] : [];
			},
		}) as never);

		rpc.set(MainContext.MainThreadEditorTabs, this.createPartialActor('MainThreadEditorTabs', {
			$closeTab: async (ids: string[], preserveFocus: boolean) => {
				const result = await this.invokeHostCallback<{ handled: boolean }>('executeWorkbenchCommand', {
					command: 'awacode.closeExtensionTabs', args: [ids, !!preserveFocus],
				});
				return result.handled;
			},
		}) as never);
		rpc.set(MainContext.MainThreadFileSystemEventService, this.createPartialActor('MainThreadFileSystemEventService', {
			$watch: (_id: string, session: number, resource: UriComponents, opts: { recursive?: boolean }) => {
				const uri = URI.revive(resource);
				if (uri.scheme !== 'file' || uri.authority) return;
				this.watchers.get(session)?.close();
				const close = () => { this.watchers.get(session)?.close(); this.watchers.delete(session); };
				try {
					const directory = statSync(uri.fsPath).isDirectory();
					const watcher = watch(uri.fsPath, { recursive: directory && !!opts.recursive, persistent: false }, (event, name) => {
						if (this.watchers.get(session) !== watcher) return;
						const changed = directory && name ? URI.file(join(uri.fsPath, name)) : uri;
						const kind = event === 'change' ? 'changed' : existsSync(changed.fsPath) ? 'created' : 'deleted';
						rpc.getProxy(ExtHostContext.ExtHostFileSystemEventService).$onFileEvent({ session,
							created: kind === 'created' ? [changed] : [], changed: kind === 'changed' ? [changed] : [], deleted: kind === 'deleted' ? [changed] : [] });
					});
					this.watchers.set(session, watcher);
					watcher.on('error', close);
				} catch (error) {
					close();
					if ((error as NodeJS.ErrnoException).code !== 'ENOENT') throw error;
				}
			},
			$unwatch: (session: number) => { this.watchers.get(session)?.close(); this.watchers.delete(session); },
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

		const resolveTerminalRecord = (rawId: number | string): ExtensionTerminalRecord | undefined => {
			if (typeof rawId === 'number') {
				return this.terminalsByNumericId.get(rawId);
			}
			const mappedNumeric = this.terminalNumericIdByExtHostId.get(String(rawId));
			return mappedNumeric !== undefined ? this.terminalsByNumericId.get(mappedNumeric) : undefined;
		};

		const resolveTerminalWireId = (rawId: number | string): string => {
			const rec = resolveTerminalRecord(rawId);
			return rec ? rec.id : String(rawId);
		};

		rpc.set(MainContext.MainThreadTerminalService, this.createPartialActor('MainThreadTerminalService', {
			$createTerminal: async (extHostTerminalId: string, config: Record<string, any> | undefined): Promise<void> => {
				this.recordCall('MainThreadTerminalService', '$createTerminal');
				const numericId = this.nextTerminalId++;
				const extId = typeof extHostTerminalId === 'string' && extHostTerminalId.length > 0
					? extHostTerminalId
					: `ext-term-${numericId}`;
				const name = typeof config?.name === 'string' ? config.name : '';
				let cwd: string | null = null;
				if (typeof config?.cwd === 'string' && config.cwd.length > 0) {
					cwd = config.cwd;
				} else if (config?.cwd && typeof config.cwd === 'object') {
					try {
						const revived = URI.revive(config.cwd as UriComponents);
						cwd = revived.fsPath || revived.toString();
					} catch {
						cwd = null;
					}
				}
				const shellPath = typeof config?.shellPath === 'string' && config.shellPath.length > 0
					? config.shellPath
					: null;
				let shellArgs: string[] | null = null;
				if (Array.isArray(config?.shellArgs)) {
					shellArgs = config.shellArgs.map(a => String(a));
				} else if (typeof config?.shellArgs === 'string') {
					shellArgs = [config.shellArgs];
				}
				let env: Record<string, string | null> | null = null;
				if (config?.env && typeof config.env === 'object' && !Array.isArray(config.env)) {
					const outEnv: Record<string, string | null> = {};
					for (const [k, v] of Object.entries(config.env as Record<string, unknown>)) {
						if (FORBIDDEN_PATH_SEGMENTS.has(k)) continue;
						outEnv[k] = typeof v === 'string' ? v : v === null ? null : String(v);
					}
					env = outEnv;
				}

				const record: ExtensionTerminalRecord = {
					id: extId,
					numericId,
					extHostTerminalId: extId,
					name,
					cwd,
					shellPath,
					shellArgs,
					env,
					disposed: false,
				};
				this.terminalsByNumericId.set(numericId, record);
				this.terminalNumericIdByExtHostId.set(extId, numericId);

				this.emitEvent('terminalCreated', {
					id: record.id,
					name: record.name,
					cwd: record.cwd,
					shellPath: record.shellPath,
					shellArgs: record.shellArgs,
					env: record.env,
				});

				const extHostTerminal = rpc.getProxy(ExtHostContext.ExtHostTerminalService);
				await Promise.resolve(
					extHostTerminal.$acceptTerminalOpened(
						numericId,
						extId,
						record.name,
						{
							name: record.name || undefined,
							executable: record.shellPath ?? undefined,
							args: record.shellArgs ?? undefined,
							cwd: record.cwd ?? undefined,
							env: record.env ?? undefined,
							isExtensionOwnedTerminal: true,
						}
					)
				).catch(() => {});
			},
			$sendText: (id: number | string, text: string, shouldExecute: boolean): void => {
				this.recordCall('MainThreadTerminalService', '$sendText');
				this.emitEvent('terminalSendText', {
					id: resolveTerminalWireId(id),
					text: typeof text === 'string' ? text : String(text ?? ''),
					addNewLine: shouldExecute !== false,
				});
			},
			$show: (id: number | string, preserveFocus: boolean): void => {
				this.recordCall('MainThreadTerminalService', '$show');
				this.emitEvent('terminalShow', {
					id: resolveTerminalWireId(id),
					preserveFocus: Boolean(preserveFocus),
				});
			},
			$hide: (id: number | string): void => {
				this.recordCall('MainThreadTerminalService', '$hide');
				this.emitEvent('terminalHide', {
					id: resolveTerminalWireId(id),
				});
			},
			$dispose: (id: number | string): void => {
				this.recordCall('MainThreadTerminalService', '$dispose');
				const rec = resolveTerminalRecord(id);
				const wireId = rec ? rec.id : String(id);
				this.emitEvent('terminalDisposed', { id: wireId });
				if (rec && !rec.disposed) {
					rec.disposed = true;
					const extHostTerminal = rpc.getProxy(ExtHostContext.ExtHostTerminalService);
					void Promise.resolve(
						extHostTerminal.$acceptTerminalClosed(rec.numericId, 0, TERMINAL_EXIT_REASON_EXTENSION as never)
					).catch(() => {});
				}
			},
			$renameWithTitle: (id: number | string, title: string): void => {
				this.recordCall('MainThreadTerminalService', '$renameWithTitle');
				const rec = resolveTerminalRecord(id);
				const nextName = typeof title === 'string' ? title : String(title ?? '');
				if (rec) {
					rec.name = nextName;
				}
				this.emitEvent('terminalRenamed', { id: rec ? rec.id : String(id), name: nextName });
			},
			$setName: (id: number | string, name: string): void => {
				this.recordCall('MainThreadTerminalService', '$setName');
				const rec = resolveTerminalRecord(id);
				const nextName = typeof name === 'string' ? name : String(name ?? '');
				if (rec) {
					rec.name = nextName;
				}
				this.emitEvent('terminalRenamed', { id: rec ? rec.id : String(id), name: nextName });
			},
			$registerProcessSupport: (isSupported: boolean): void => {
				this.recordCall('MainThreadTerminalService', '$registerProcessSupport');
				this.startupRegistrations.push({
					actor: 'MainThreadTerminalService',
					method: '$registerProcessSupport',
					detail: { isSupported },
				});
			},
			$registerProfileProvider: (_id: string, _extensionIdentifier: string): void => {
				this.recordCall('MainThreadTerminalService', '$registerProfileProvider');
			},
			$unregisterProfileProvider: (_id: string): void => {
				this.recordCall('MainThreadTerminalService', '$unregisterProfileProvider');
			},
			$registerCompletionProvider: (_id: string, _extensionIdentifier: string, ..._triggerCharacters: string[]): void => {
				this.recordCall('MainThreadTerminalService', '$registerCompletionProvider');
			},
			$unregisterCompletionProvider: (_id: string): void => {
				this.recordCall('MainThreadTerminalService', '$unregisterCompletionProvider');
			},
			$registerQuickFixProvider: (_id: string, _extensionIdentifier: string): void => {
				this.recordCall('MainThreadTerminalService', '$registerQuickFixProvider');
			},
			$unregisterQuickFixProvider: (_id: string): void => {
				this.recordCall('MainThreadTerminalService', '$unregisterQuickFixProvider');
			},
			$setEnvironmentVariableCollection: (): void => {
				this.recordCall('MainThreadTerminalService', '$setEnvironmentVariableCollection');
			},
			$startSendingDataEvents: (): void => {
				this.recordCall('MainThreadTerminalService', '$startSendingDataEvents');
			},
			$stopSendingDataEvents: (): void => {
				this.recordCall('MainThreadTerminalService', '$stopSendingDataEvents');
			},
			$startSendingCommandEvents: (): void => {
				this.recordCall('MainThreadTerminalService', '$startSendingCommandEvents');
			},
			$stopSendingCommandEvents: (): void => {
				this.recordCall('MainThreadTerminalService', '$stopSendingCommandEvents');
			},
			$startLinkProvider: (): void => {
				this.recordCall('MainThreadTerminalService', '$startLinkProvider');
			},
			$stopLinkProvider: (): void => {
				this.recordCall('MainThreadTerminalService', '$stopLinkProvider');
			},
			$sendProcessData: (_terminalId: number, _data: string): void => {
				this.recordCall('MainThreadTerminalService', '$sendProcessData');
			},
			$sendProcessReady: (_terminalId: number, _pid: number, _cwd: string, _windowsPty: unknown): void => {
				this.recordCall('MainThreadTerminalService', '$sendProcessReady');
			},
			$sendProcessProperty: (_terminalId: number, _property: unknown): void => {
				this.recordCall('MainThreadTerminalService', '$sendProcessProperty');
			},
			$sendProcessExit: (_terminalId: number, _exitCode: number | undefined): void => {
				this.recordCall('MainThreadTerminalService', '$sendProcessExit');
			},
		}) as never);

		rpc.set(MainContext.MainThreadTerminalShellIntegration, this.createPartialActor('MainThreadTerminalShellIntegration', {
			$executeCommand: (_terminalId: number, _commandLine: string): void => {
				this.recordCall('MainThreadTerminalShellIntegration', '$executeCommand');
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
			$registerDebugTypes: (debugTypes: string[]): void => {
				this.recordCall('MainThreadDebugService', '$registerDebugTypes');
				const list = Array.isArray(debugTypes)
					? debugTypes.filter((t): t is string => typeof t === 'string' && t.length > 0)
					: [];
				this.startupRegistrations.push({
					actor: 'MainThreadDebugService',
					method: '$registerDebugTypes',
					detail: { debugTypes: list },
				});
				for (const t of list) {
					this.registeredDebugTypes.add(t);
				}
				this.emitEvent('debugTypesRegistered', { debugTypes: [...this.registeredDebugTypes] });
			},
			$sessionCached: (_sessionID: string): void => {
				this.recordCall('MainThreadDebugService', '$sessionCached');
			},
			$acceptDAMessage: (_handle: number, _message: unknown): void => {
				this.recordCall('MainThreadDebugService', '$acceptDAMessage');
			},
			$acceptDAError: (_handle: number, _name: string, _message: string, _stack: string | undefined): void => {
				this.recordCall('MainThreadDebugService', '$acceptDAError');
			},
			$acceptDAExit: (_handle: number, _code: number | undefined, _signal: string | undefined): void => {
				this.recordCall('MainThreadDebugService', '$acceptDAExit');
			},
			$registerDebugConfigurationProvider: async (
				type: string,
				triggerKind: number,
				hasProvideMethod: boolean,
				hasResolveMethod: boolean,
				hasResolve2Method: boolean,
				handle: number
			): Promise<void> => {
				this.recordCall('MainThreadDebugService', '$registerDebugConfigurationProvider');
				this.debugConfigProviders.set(handle, {
					type: typeof type === 'string' ? type : '',
					triggerKind: typeof triggerKind === 'number' ? triggerKind : 1,
					hasProvide: Boolean(hasProvideMethod),
					hasResolve: Boolean(hasResolveMethod),
					hasResolve2: Boolean(hasResolve2Method),
				});
				if (typeof type === 'string' && type.length > 0 && !this.registeredDebugTypes.has(type)) {
					this.registeredDebugTypes.add(type);
					this.emitEvent('debugTypesRegistered', { debugTypes: [...this.registeredDebugTypes] });
				}
			},
			$unregisterDebugConfigurationProvider: (handle: number): void => {
				this.recordCall('MainThreadDebugService', '$unregisterDebugConfigurationProvider');
				this.debugConfigProviders.delete(handle);
			},
			$registerDebugAdapterDescriptorFactory: async (type: string, handle: number): Promise<void> => {
				this.recordCall('MainThreadDebugService', '$registerDebugAdapterDescriptorFactory');
				this.debugAdapterFactories.set(handle, { type: typeof type === 'string' ? type : '' });
				if (typeof type === 'string' && type.length > 0 && !this.registeredDebugTypes.has(type)) {
					this.registeredDebugTypes.add(type);
					this.emitEvent('debugTypesRegistered', { debugTypes: [...this.registeredDebugTypes] });
				}
			},
			$unregisterDebugAdapterDescriptorFactory: (handle: number): void => {
				this.recordCall('MainThreadDebugService', '$unregisterDebugAdapterDescriptorFactory');
				this.debugAdapterFactories.delete(handle);
			},
			$startDebugging: async (
				folder: UriComponents | undefined,
				nameOrConfig: string | Record<string, unknown>,
				_options: unknown
			): Promise<boolean> => {
				this.recordCall('MainThreadDebugService', '$startDebugging');
				let folderUri: string | null = null;
				if (folder && typeof folder === 'object') {
					try {
						folderUri = URI.revive(folder).toString();
					} catch {
						folderUri = null;
					}
				}
				let name: string | null = null;
				let configJson: string | null = null;
				if (typeof nameOrConfig === 'string') {
					name = nameOrConfig;
				} else if (nameOrConfig && typeof nameOrConfig === 'object') {
					name = typeof nameOrConfig.name === 'string' ? nameOrConfig.name : null;
					configJson = JSON.stringify(nameOrConfig);
				}
				this.emitEvent('debugStartRequested', {
					folderUri,
					name,
					configJson,
				});
				return true;
			},
			$stopDebugging: async (sessionId: string | undefined): Promise<void> => {
				this.recordCall('MainThreadDebugService', '$stopDebugging');
				this.emitEvent('debugStopRequested', {
					sessionId: typeof sessionId === 'string' && sessionId.length > 0 ? sessionId : null,
				});
			},
			$setDebugSessionName: (_id: string, _name: string): void => {
				this.recordCall('MainThreadDebugService', '$setDebugSessionName');
			},
			$customDebugAdapterRequest: async (_id: string, _command: string, _args: unknown): Promise<undefined> => {
				this.recordCall('MainThreadDebugService', '$customDebugAdapterRequest');
				return undefined;
			},
			$getDebugProtocolBreakpoint: async (_id: string, _breakpointId: string): Promise<undefined> => {
				this.recordCall('MainThreadDebugService', '$getDebugProtocolBreakpoint');
				return undefined;
			},
			$appendDebugConsole: (value: string): void => {
				this.recordCall('MainThreadDebugService', '$appendDebugConsole');
				this.emitEvent('debugConsoleAppend', {
					value: typeof value === 'string' ? value : String(value ?? ''),
				});
			},
			$registerBreakpoints: async (_breakpoints: unknown[]): Promise<void> => {
				this.recordCall('MainThreadDebugService', '$registerBreakpoints');
			},
			$unregisterBreakpoints: async (_breakpointIds: string[], _functionBreakpointIds: string[], _dataBreakpointIds: string[]): Promise<void> => {
				this.recordCall('MainThreadDebugService', '$unregisterBreakpoints');
			},
			$startBreakpointEvents: (): void => {
				this.recordCall('MainThreadDebugService', '$startBreakpointEvents');
			},
			$registerDebugVisualizer: (_extensionId: string, _id: string): void => {
				this.recordCall('MainThreadDebugService', '$registerDebugVisualizer');
			},
			$unregisterDebugVisualizer: (_extensionId: string, _id: string): void => {
				this.recordCall('MainThreadDebugService', '$unregisterDebugVisualizer');
			},
			$registerDebugVisualizerTree: (_treeId: string, _canEdit: boolean): void => {
				this.recordCall('MainThreadDebugService', '$registerDebugVisualizerTree');
			},
			$unregisterDebugVisualizerTree: (_treeId: string): void => {
				this.recordCall('MainThreadDebugService', '$unregisterDebugVisualizerTree');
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

		rpc.set(MainContext.MainThreadDocumentContentProviders, this.createPartialActor('MainThreadDocumentContentProviders', {
			$registerTextContentProvider: (handle: number, scheme: string) => { this.textProviders.set(scheme, handle); },
			$unregisterTextContentProvider: (handle: number) => {
				for (const [scheme, id] of this.textProviders) if (id === handle) this.textProviders.delete(scheme);
			},
			// No desktop consumer yet: emitting would serialize the full document over stdio on every refresh.
			$onVirtualDocumentChange: async (_uri: UriComponents, _text: string) => { },
		}) as never);
		rpc.set(MainContext.MainThreadUrls, this.createPartialActor('MainThreadUrls', {
			$registerUriHandler: async (handle: number, id: { value: string }) => { this.uriHandlers.set(handle, id.value); },
			$unregisterUriHandler: async (handle: number) => { this.uriHandlers.delete(handle); },
			$createAppUri: async (uri: UriComponents) => URI.revive(uri).with({ scheme: 'awacode' }),
		}) as never);

		// --- MainThreadFileSystem ---
		rpc.set(MainContext.MainThreadFileSystem, this.createPartialActor('MainThreadFileSystem', {
			$registerFileSystemProvider: async (handle: number, scheme: string) => {
				this.recordCall('MainThreadFileSystem', '$registerFileSystemProvider');
				this.fileProviders.set(scheme, handle);
				this.startupRegistrations.push({
					actor: 'MainThreadFileSystem',
					method: '$registerFileSystemProvider',
					detail: { handle, scheme },
				});
			},
			$unregisterProvider: (handle: number) => {
				for (const [scheme, id] of this.fileProviders) if (id === handle) this.fileProviders.delete(scheme);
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
				if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
				throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
			},
		}) as never);

		// --- MainThreadLocalization ---
		rpc.set(MainContext.MainThreadLocalization, this.createPartialActor('MainThreadLocalization', {
			$fetchBuiltInBundleUri: async () => {
				this.recordCall('MainThreadLocalization', '$fetchBuiltInBundleUri');
				return undefined;
			},
			$fetchBundleContents: async (uri: UriComponents) => {
				const bundle = uri?.scheme === 'file' && !uri.authority && !uri.query && !uri.fragment && typeof uri.path === 'string'
					? this.localizationBundles.get(uri.path) : undefined;
				if (bundle) {
					try {
						const contents = readRegisteredLocalizationBundle(bundle);
						this.recordCall('MainThreadLocalization', '$fetchBundleContents');
						return contents;
					}
					catch { /* Code OSS falls back to the source message. Do not send local paths in errors. */ }
				}
				throw new Error('Localization bundle unavailable.');
			},
		}) as never);

		// --- MainThreadWorkspace ---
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
			$startFileSearch: (folder: UriComponents | null, options: IFileQueryBuilderOptions<UriComponents>, token: CancellationToken) => {
				this.recordCall('MainThreadWorkspace', '$startFileSearch');
				return searchWorkspaceFiles(this.workspaceFolderUris, URI.revive(folder ?? undefined), options, token);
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
						if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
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
						if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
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
						if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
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
						if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
						throw new Error(`[AwA.Code Bridge] Unsupported MainThread RPC: ${sig}`);
					}
					throw err;
				}
			},
			$registerTextEditorDecorationType: (
				_extensionId: ExtensionIdentifier,
				key: string,
				options: IDecorationRenderOptions
			): void => {
				this.recordCall('MainThreadTextEditors', '$registerTextEditorDecorationType');
				const opts = options ?? {};
				const borderRaw = opts.border ?? opts.dark?.border ?? opts.light?.border;
				const wireOpts: WireDecorationTypeOptions = {
					key: String(key),
					color: extractThemeOrColorString(opts.color ?? opts.dark?.color ?? opts.light?.color),
					backgroundColor: extractThemeOrColorString(opts.backgroundColor ?? opts.dark?.backgroundColor ?? opts.light?.backgroundColor),
					border: typeof borderRaw === 'string' && borderRaw.length > 0 ? borderRaw : null,
					isWholeLine: Boolean(opts.isWholeLine),
					overviewRulerColor: extractThemeOrColorString(opts.overviewRulerColor ?? opts.dark?.overviewRulerColor ?? opts.light?.overviewRulerColor),
					before: normalizeDecorationAttachment(opts.before ?? opts.dark?.before ?? opts.light?.before),
					after: normalizeDecorationAttachment(opts.after ?? opts.dark?.after ?? opts.light?.after),
				};
				this.decorationTypes.set(wireOpts.key, wireOpts);
				this.emitEvent('decorationTypeRegistered', { ...wireOpts });
			},
			$removeTextEditorDecorationType: (key: string): void => {
				this.recordCall('MainThreadTextEditors', '$removeTextEditorDecorationType');
				const k = String(key);
				this.decorationTypes.delete(k);
				this.emitEvent('decorationTypeRemoved', { key: k });
			},
			$trySetDecorations: async (id: string, key: string, ranges: IDecorationOptions[]): Promise<void> => {
				this.recordCall('MainThreadTextEditors', '$trySetDecorations');
				const editor = this.syncedEditors.get(id);
				if (!editor) {
					throw new Error(`Illegal argument: TextEditor(${id})`);
				}
				const wireRanges: WireDecorationRange[] = [];
				if (Array.isArray(ranges)) {
					for (const item of ranges) {
						if (!item || !item.range) {
							continue;
						}
						const ro = item.renderOptions;
						wireRanges.push({
							startLineNumber: item.range.startLineNumber,
							startColumn: item.range.startColumn,
							endLineNumber: item.range.endLineNumber,
							endColumn: item.range.endColumn,
							hoverMessage: extractDecorationHoverMessage(item.hoverMessage),
							before: normalizeDecorationAttachment(ro?.before ?? ro?.dark?.before ?? ro?.light?.before),
							after: normalizeDecorationAttachment(ro?.after ?? ro?.dark?.after ?? ro?.light?.after),
						});
					}
				}
				this.emitEvent('editorDecorationsChanged', {
					editorId: id,
					documentUri: editor.documentUri,
					decorationKey: String(key),
					ranges: wireRanges,
				});
			},
			$trySetDecorationsFast: async (id: string, key: string, ranges: number[]): Promise<void> => {
				this.recordCall('MainThreadTextEditors', '$trySetDecorationsFast');
				const editor = this.syncedEditors.get(id);
				if (!editor) {
					throw new Error(`Illegal argument: TextEditor(${id})`);
				}
				const wireRanges: WireDecorationRange[] = [];
				if (Array.isArray(ranges)) {
					for (let i = 0; i + 3 < ranges.length; i += 4) {
						wireRanges.push({
							startLineNumber: ranges[i],
							startColumn: ranges[i + 1],
							endLineNumber: ranges[i + 2],
							endColumn: ranges[i + 3],
							hoverMessage: null,
							before: null,
							after: null,
						});
					}
				}
				this.emitEvent('editorDecorationsChanged', {
					editorId: id,
					documentUri: editor.documentUri,
					decorationKey: String(key),
					ranges: wireRanges,
				});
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
						if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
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
				if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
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
						if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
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
						if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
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
						if (this.unsupportedCalls.size < 512) this.unsupportedCalls.add(sig);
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

		rpc.set(MainContext.MainThreadWebviews, this.createPartialActor('MainThreadWebviews', {
			$setHtml: (handle: string, html: string) => this.webviewEvent(handle, 'html', { html }),
			$setOptions: (handle: string, options: WebviewOptions) => this.webviewEvent(handle, 'options', this.webviewOptions(options)),
			$postMessage: (handle: string, message: string, ...buffers: VSBuffer[]) => this.postToWebview(handle, message, buffers),
		}) as never);
		rpc.set(MainContext.MainThreadWebviewPanels, this.createPartialActor('MainThreadWebviewPanels', {
			$createWebviewPanel: (extension: WebviewOwner, handle: string, viewType: string,
				init: { title: string; webviewOptions: WebviewOptions; panelOptions: { retainContextWhenHidden?: boolean }; serializeBuffersForPostMessage: boolean },
				show: { viewColumn?: number; preserveFocus?: boolean }) => {
				this.webviews.set(handle, { viewType, sidebar: false, inflight: 0 });
				this.webviewEvent(handle, 'create', {
					extensionId: extension.id.value, viewType, title: init.title, ...show,
					retainContextWhenHidden: !!init.panelOptions.retainContextWhenHidden,
					serializeBuffersForPostMessage: init.serializeBuffersForPostMessage, ...this.webviewOptions(init.webviewOptions),
				});
			},
			$disposeWebview: (handle: string) => this.disposeWebviewFromExtension(handle),
			$reveal: (handle: string, show: { viewColumn?: number; preserveFocus?: boolean }) => this.webviewEvent(handle, 'reveal', { ...show }),
			$setTitle: (handle: string, title: string) => this.webviewEvent(handle, 'title', { title }),
			$setIconPath: (handle: string, icon: unknown) => this.webviewEvent(handle, 'icon', { icon }),
			$registerSerializer: (viewType: string) => { this.panelSerializers.add(viewType); },
			$unregisterSerializer: (viewType: string) => { this.panelSerializers.delete(viewType); },
		}) as never);
		rpc.set(MainContext.MainThreadWebviewViews, this.createPartialActor('MainThreadWebviewViews', {
			$registerWebviewViewProvider: (extension: WebviewOwner, viewType: string, options: WebviewProvider['options']) => {
				this.webviewProviders.set(viewType, { extension, options });
			},
			$unregisterWebviewViewProvider: (viewType: string) => {
				this.webviewProviders.delete(viewType);
				for (const [handle, view] of [...this.webviews]) if (view.sidebar && view.viewType === viewType) this.disposeWebviewFromExtension(handle);
			},
			$setWebviewViewTitle: (handle: string, title: string) => this.webviewEvent(handle, 'title', { title }),
			$setWebviewViewDescription: (handle: string, description: string) => this.webviewEvent(handle, 'description', { description }),
			$setWebviewViewBadge: (handle: string, badge: unknown) => this.webviewEvent(handle, 'badge', { badge }),
			$show: (handle: string, preserveFocus: boolean) => this.webviewEvent(handle, 'reveal', { preserveFocus }),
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

		// --- MainThreadDiagnostics ($changeMany / $clear) ---
		rpc.set(MainContext.MainThreadDiagnostics, this.createPartialActor('MainThreadDiagnostics', {
			$changeMany: (owner: string, entries: IMarkerChange[]): void => {
				this.recordCall('MainThreadDiagnostics', '$changeMany');
				const ownerId = typeof owner === 'string' ? owner : String(owner ?? '');
				const wireEntries: Array<{ uri: string; markers: WireDiagnosticMarker[] }> = [];
				if (Array.isArray(entries)) {
					for (const entry of entries) {
						if (!Array.isArray(entry) || !entry[0]) {
							continue;
						}
						const uriStr = URI.revive(entry[0]).toString();
						const rawMarkers = entry[1];
						const markers: WireDiagnosticMarker[] = Array.isArray(rawMarkers)
							? rawMarkers.map(normalizeDiagnosticMarker)
							: [];
						wireEntries.push({ uri: uriStr, markers });
					}
				}
				this.emitEvent('diagnosticsChanged', {
					owner: ownerId,
					entries: wireEntries,
				});
			},
			$clear: (owner: string): void => {
				this.recordCall('MainThreadDiagnostics', '$clear');
				const ownerId = typeof owner === 'string' ? owner : String(owner ?? '');
				this.emitEvent('diagnosticsCleared', { owner: ownerId });
			},
		}) as never);

		// --- MainThreadLanguageFeatures ---
		const registerFeature = (
			method: string,
			handle: number,
			kind: string,
			selector?: readonly IDocumentFilterDto[],
			triggerCharacters?: readonly string[],
			displayName?: string | null,
			supportsResolve = false,
			semanticTokensLegend?: WireSemanticTokensLegend | null
		): void => {
			this.recordCall('MainThreadLanguageFeatures', method);
			const reg: WireLanguageFeatureRegistration = {
				handle,
				kind,
				selectors: normalizeDocumentSelectors(selector),
				triggerCharacters: Array.isArray(triggerCharacters)
					? triggerCharacters.filter((c): c is string => typeof c === 'string' && c.length > 0)
					: [],
				displayName: typeof displayName === 'string' && displayName.length > 0 ? displayName : null,
				supportsResolve: Boolean(supportsResolve),
				semanticTokensLegend: semanticTokensLegend ?? null,
			};
			this.languageFeatureRegistrations.set(handle, reg);
			this.emitEvent('languageFeatureRegistered', { ...reg });
		};

		rpc.set(MainContext.MainThreadLanguageFeatures, this.createPartialActor('MainThreadLanguageFeatures', {
			$unregister: (handle: number): void => {
				this.recordCall('MainThreadLanguageFeatures', '$unregister');
				this.languageFeatureRegistrations.delete(handle);
				this.emitEvent('languageFeatureUnregistered', { handle });
			},
			$registerHoverProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerHoverProvider', handle, 'hover', selector);
			},
			$registerDocumentFormattingSupport: (
				handle: number,
				selector: IDocumentFilterDto[],
				_extensionId: ExtensionIdentifier,
				displayName: string
			): void => {
				registerFeature('$registerDocumentFormattingSupport', handle, 'documentFormatting', selector, undefined, displayName);
			},
			$registerRangeFormattingSupport: (
				handle: number,
				selector: IDocumentFilterDto[],
				_extensionId: ExtensionIdentifier,
				displayName: string,
				_supportRanges?: boolean
			): void => {
				registerFeature('$registerRangeFormattingSupport', handle, 'rangeFormatting', selector, undefined, displayName);
			},
			$registerCodeActionSupport: (
				handle: number,
				selector: IDocumentFilterDto[],
				_metadata: ICodeActionProviderMetadataDto,
				displayName: string,
				_extensionID: string,
				supportsResolve: boolean
			): void => {
				registerFeature('$registerCodeActionSupport', handle, 'codeActions', selector, undefined, displayName, supportsResolve);
			},
			$registerQuickFixSupport: (
				handle: number,
				selector: IDocumentFilterDto[],
				_metadata: ICodeActionProviderMetadataDto,
				displayName: string,
				_documentation?: unknown,
				supportsResolve?: boolean
			): void => {
				registerFeature('$registerQuickFixSupport', handle, 'codeActions', selector, undefined, displayName, Boolean(supportsResolve));
			},
			$registerCompletionsProvider: (
				handle: number,
				selector: IDocumentFilterDto[],
				triggerCharacters: string[],
				supportsResolveDetails: boolean,
				_extensionId: ExtensionIdentifier
			): void => {
				registerFeature('$registerCompletionsProvider', handle, 'completion', selector, triggerCharacters, null, supportsResolveDetails);
			},
			$registerSuggestSupport: (
				handle: number,
				selector: IDocumentFilterDto[],
				triggerCharacters: string[],
				supportsResolveDetails: boolean,
				displayName?: string
			): void => {
				registerFeature('$registerSuggestSupport', handle, 'completion', selector, triggerCharacters, displayName ?? null, supportsResolveDetails);
			},
			$registerDefinitionSupport: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerDefinitionSupport', handle, 'definition', selector);
			},
			$registerCodeLensSupport: (handle: number, selector: IDocumentFilterDto[], _eventHandle: number | undefined): void => {
				registerFeature('$registerCodeLensSupport', handle, 'codeLens', selector);
			},
			$emitCodeLensEvent: (eventHandle: number, _event?: unknown): void => {
				this.recordCall('MainThreadLanguageFeatures', '$emitCodeLensEvent');
				this.emitEvent('languageFeatureEvent', { kind: 'codeLens', eventHandle });
			},
			$registerInlayHintsProvider: (
				handle: number,
				selector: IDocumentFilterDto[],
				supportsResolve: boolean,
				_eventHandle: number | undefined,
				displayName: string | undefined
			): void => {
				registerFeature('$registerInlayHintsProvider', handle, 'inlayHints', selector, undefined, displayName ?? null, supportsResolve);
			},
			$emitInlayHintsEvent: (eventHandle: number): void => {
				this.recordCall('MainThreadLanguageFeatures', '$emitInlayHintsEvent');
				this.emitEvent('languageFeatureEvent', { kind: 'inlayHints', eventHandle });
			},
			$registerReferenceSupport: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerReferenceSupport', handle, 'references', selector);
			},
			$registerTypeDefinitionSupport: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerTypeDefinitionSupport', handle, 'typeDefinition', selector);
			},
			$registerImplementationSupport: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerImplementationSupport', handle, 'implementation', selector);
			},
			$registerDeclarationSupport: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerDeclarationSupport', handle, 'declaration', selector);
			},
			$registerDocumentSymbolProvider: (handle: number, selector: IDocumentFilterDto[], label: string): void => {
				registerFeature('$registerDocumentSymbolProvider', handle, 'documentSymbols', selector, undefined, label);
			},
			$registerDocumentSymbolSupport: (handle: number, selector: IDocumentFilterDto[], label?: string): void => {
				registerFeature('$registerDocumentSymbolSupport', handle, 'documentSymbols', selector, undefined, label ?? null);
			},
			$registerSignatureHelpProvider: (
				handle: number,
				selector: IDocumentFilterDto[],
				metadata?: { triggerCharacters?: readonly string[]; retriggerCharacters?: readonly string[] }
			): void => {
				const triggers = Array.isArray(metadata?.triggerCharacters)
					? metadata.triggerCharacters.filter((c): c is string => typeof c === 'string')
					: undefined;
				registerFeature('$registerSignatureHelpProvider', handle, 'signatureHelp', selector, triggers);
			},
			$registerDocumentSemanticTokensProvider: (
				handle: number,
				selector: IDocumentFilterDto[],
				legend?: { tokenTypes?: readonly string[]; tokenModifiers?: readonly string[] },
				_eventHandle?: number
			): void => {
				const normalizedLegend: WireSemanticTokensLegend = {
					tokenTypes: Array.isArray(legend?.tokenTypes)
						? legend.tokenTypes.filter((t): t is string => typeof t === 'string')
						: [],
					tokenModifiers: Array.isArray(legend?.tokenModifiers)
						? legend.tokenModifiers.filter((m): m is string => typeof m === 'string')
						: [],
				};
				registerFeature('$registerDocumentSemanticTokensProvider', handle, 'documentSemanticTokens', selector, undefined, null, false, normalizedLegend);
			},
			$emitDocumentSemanticTokensEvent: (eventHandle: number): void => {
				this.recordCall('MainThreadLanguageFeatures', '$emitDocumentSemanticTokensEvent');
				this.emitEvent('languageFeatureEvent', { kind: 'documentSemanticTokens', eventHandle });
			},
			$registerDocumentRangeSemanticTokensProvider: (
				handle: number,
				selector: IDocumentFilterDto[],
				legend?: { tokenTypes?: readonly string[]; tokenModifiers?: readonly string[] },
				_eventHandle?: number
			): void => {
				const normalizedLegend: WireSemanticTokensLegend = {
					tokenTypes: Array.isArray(legend?.tokenTypes)
						? legend.tokenTypes.filter((t): t is string => typeof t === 'string')
						: [],
					tokenModifiers: Array.isArray(legend?.tokenModifiers)
						? legend.tokenModifiers.filter((m): m is string => typeof m === 'string')
						: [],
				};
				registerFeature('$registerDocumentRangeSemanticTokensProvider', handle, 'documentRangeSemanticTokens', selector, undefined, null, false, normalizedLegend);
			},
			$emitDocumentRangeSemanticTokensEvent: (eventHandle: number): void => {
				this.recordCall('MainThreadLanguageFeatures', '$emitDocumentRangeSemanticTokensEvent');
				this.emitEvent('languageFeatureEvent', { kind: 'documentRangeSemanticTokens', eventHandle });
			},
			$registerFoldingRangeProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerFoldingRangeProvider', handle, 'other', selector);
			},
			$emitFoldingRangeEvent: (_eventHandle: number): void => {
				this.recordCall('MainThreadLanguageFeatures', '$emitFoldingRangeEvent');
			},
			$registerRenameSupport: (handle: number, selector: IDocumentFilterDto[], supportsResolveInitialValues?: boolean): void => {
				registerFeature('$registerRenameSupport', handle, 'rename', selector, undefined, null, Boolean(supportsResolveInitialValues));
			},
			$registerDocumentHighlightProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerDocumentHighlightProvider', handle, 'other', selector);
			},
			$registerMultiDocumentHighlightProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerMultiDocumentHighlightProvider', handle, 'other', selector);
			},
			$registerDocumentLinkProvider: (handle: number, selector: IDocumentFilterDto[], supportsResolve?: boolean): void => {
				registerFeature('$registerDocumentLinkProvider', handle, 'other', selector, undefined, null, Boolean(supportsResolve));
			},
			$registerDocumentColorProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerDocumentColorProvider', handle, 'other', selector);
			},
			$registerColorProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerColorProvider', handle, 'other', selector);
			},
			$registerCallHierarchyProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerCallHierarchyProvider', handle, 'other', selector);
			},
			$registerCallHierarchySupport: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerCallHierarchySupport', handle, 'other', selector);
			},
			$registerTypeHierarchyProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerTypeHierarchyProvider', handle, 'other', selector);
			},
			$registerTypeHierarchySupport: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerTypeHierarchySupport', handle, 'other', selector);
			},
			$registerOnTypeFormattingSupport: (handle: number, selector: IDocumentFilterDto[], triggerCharacters: string[]): void => {
				registerFeature('$registerOnTypeFormattingSupport', handle, 'other', selector, triggerCharacters);
			},
			$registerNavigateTypeSupport: (handle: number, supportsResolve?: boolean): void => {
				registerFeature('$registerNavigateTypeSupport', handle, 'other', undefined, undefined, null, Boolean(supportsResolve));
			},
			$registerWorkspaceSymbolSupport: (handle: number, supportsResolve?: boolean): void => {
				registerFeature('$registerWorkspaceSymbolSupport', handle, 'other', undefined, undefined, null, Boolean(supportsResolve));
			},
			$registerSelectionRangeProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerSelectionRangeProvider', handle, 'other', selector);
			},
			$registerLinkedEditingRangeProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerLinkedEditingRangeProvider', handle, 'other', selector);
			},
			$registerEvaluatableExpressionProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerEvaluatableExpressionProvider', handle, 'other', selector);
			},
			$registerInlineValuesProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerInlineValuesProvider', handle, 'other', selector);
			},
			$emitInlineValuesEvent: (_eventHandle: number): void => {
				this.recordCall('MainThreadLanguageFeatures', '$emitInlineValuesEvent');
			},
			$registerInlineCompletionsSupport: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerInlineCompletionsSupport', handle, 'other', selector);
			},
			$emitInlineCompletionsChange: (_handle: number): void => {
				this.recordCall('MainThreadLanguageFeatures', '$emitInlineCompletionsChange');
			},
			$emitInlineCompletionModelInfoChange: (_handle: number): void => {
				this.recordCall('MainThreadLanguageFeatures', '$emitInlineCompletionModelInfoChange');
			},
			$emitInlineCompletionProviderOptionsChange: (_handle: number): void => {
				this.recordCall('MainThreadLanguageFeatures', '$emitInlineCompletionProviderOptionsChange');
			},
			$registerPasteEditProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerPasteEditProvider', handle, 'other', selector);
			},
			$registerDocumentOnDropEditProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerDocumentOnDropEditProvider', handle, 'other', selector);
			},
			$registerNewSymbolNamesProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerNewSymbolNamesProvider', handle, 'other', selector);
			},
			$registerStructuralDiffProvider: (handle: number, selector: IDocumentFilterDto[]): void => {
				registerFeature('$registerStructuralDiffProvider', handle, 'other', selector);
			},
			$setLanguageConfiguration: (handle: number, languageId: string): void => {
				registerFeature('$setLanguageConfiguration', handle, 'other', [{ $serialized: true, language: languageId }]);
			},
		}) as never);

		// --- MainThreadTesting ---
		const decodeTestBufferOrString = (raw: unknown): string => {
			if (typeof raw === 'string') {
				return raw;
			}
			if (raw instanceof VSBuffer) {
				return raw.toString();
			}
			if (raw instanceof Uint8Array) {
				return Buffer.from(raw).toString('utf8');
			}
			if (raw && typeof raw === 'object' && 'buffer' in raw) {
				const inner = (raw as { buffer?: unknown }).buffer;
				if (inner instanceof Uint8Array) {
					return Buffer.from(inner).toString('utf8');
				}
			}
			return String(raw ?? '');
		};

		const extractTestMessageText = (raw: unknown): string | null => {
			if (raw === null || raw === undefined) {
				return null;
			}
			if (typeof raw === 'string') {
				return raw;
			}
			if (Array.isArray(raw)) {
				const parts: string[] = [];
				for (const item of raw) {
					const text = extractTestMessageText(item);
					if (text) {
						parts.push(text);
					}
				}
				return parts.length > 0 ? parts.join('\n') : null;
			}
			if (typeof raw === 'object') {
				const rec = raw as { message?: unknown; value?: unknown };
				if (rec.message !== undefined) {
					return extractMarkdownOrString(rec.message);
				}
				return extractMarkdownOrString(rec);
			}
			return String(raw);
		};

		const mapTestProfileGroupToKind = (group: unknown): number => {
			if (typeof group !== 'number') {
				return 1;
			}
			if (group === TEST_PROFILE_BITSET_DEBUG) {
				return 2;
			}
			if (group === TEST_PROFILE_BITSET_COVERAGE) {
				return 3;
			}
			if (group === TEST_PROFILE_BITSET_RUN) {
				return 1;
			}
			if (group === 1 || group === 2 || group === 3) {
				return group;
			}
			return 1;
		};

		const getOrCreateController = (controllerId: string): TestControllerRecord => {
			let rec = this.testControllers.get(controllerId);
			if (!rec) {
				rec = {
					controllerId,
					label: controllerId,
					canRefresh: false,
					items: new Map<string, WireTestItem>(),
					profiles: new Map<number, WireTestRunProfile>(),
				};
				this.testControllers.set(controllerId, rec);
			}
			return rec;
		};

		const extractRangeOrNull = (raw: unknown): IRange | null => {
			if (!raw || typeof raw !== 'object') {
				return null;
			}
			const r = raw as Partial<IRange>;
			if (typeof r.startLineNumber === 'number' && typeof r.startColumn === 'number') {
				return {
					startLineNumber: r.startLineNumber,
					startColumn: r.startColumn,
					endLineNumber: typeof r.endLineNumber === 'number' ? r.endLineNumber : r.startLineNumber,
					endColumn: typeof r.endColumn === 'number' ? r.endColumn : r.startColumn,
				};
			}
			return null;
		};

		const extractUriStringOrNull = (raw: unknown): string | null => {
			if (!raw) {
				return null;
			}
			if (typeof raw === 'string') {
				return raw;
			}
			if (typeof raw === 'object') {
				try {
					return URI.revive(raw as UriComponents).toString();
				} catch {
					return null;
				}
			}
			return null;
		};

		const emitTestRunOutput = (
			runId: string,
			taskId: string,
			outputRaw: unknown,
			locationRaw?: unknown,
			testId?: string
		): void => {
			const loc = locationRaw && typeof locationRaw === 'object' ? (locationRaw as { uri?: unknown; range?: unknown }) : null;
			this.emitEvent('testRunOutput', {
				runId,
				taskId: taskId ?? '',
				output: decodeTestBufferOrString(outputRaw),
				testId: typeof testId === 'string' && testId.length > 0 ? testId : null,
				locationUri: loc ? extractUriStringOrNull(loc.uri) : null,
				locationRange: loc ? extractRangeOrNull(loc.range) : null,
			});
		};

		const emitTestStateUpdate = (
			runId: string,
			taskId: string,
			testId: string,
			state: number,
			duration?: number
		): void => {
			const msgKey = `${runId}:${testId}`;
			const bufferedMessage = this.pendingTestMessages.get(msgKey) ?? null;
			if (bufferedMessage !== null) {
				this.pendingTestMessages.delete(msgKey);
			}
			this.emitEvent('testStateUpdated', {
				runId,
				taskId: taskId ?? '',
				testId,
				state: typeof state === 'number' ? state : 0,
				duration: typeof duration === 'number' && Number.isFinite(duration) ? duration : null,
				message: bufferedMessage,
			});
		};

		rpc.set(MainContext.MainThreadTesting, this.createPartialActor('MainThreadTesting', {
			$registerTestController: (controllerId: string, label: string, capabilityOrCanRefresh: number | boolean): void => {
				this.recordCall('MainThreadTesting', '$registerTestController');
				const canRefresh = typeof capabilityOrCanRefresh === 'boolean'
					? capabilityOrCanRefresh
					: Boolean(typeof capabilityOrCanRefresh === 'number' && (capabilityOrCanRefresh & TEST_CAPABILITY_REFRESH));
				const rec = getOrCreateController(controllerId);
				rec.label = typeof label === 'string' && label.length > 0 ? label : controllerId;
				rec.canRefresh = canRefresh;
				this.emitEvent('testControllerRegistered', {
					controllerId: rec.controllerId,
					label: rec.label,
					canRefresh: rec.canRefresh,
				});
			},
			$updateController: (controllerId: string, patch: { label?: string; capabilities?: number }): void => {
				this.recordCall('MainThreadTesting', '$updateController');
				const rec = getOrCreateController(controllerId);
				if (typeof patch?.label === 'string') {
					rec.label = patch.label;
				}
				if (typeof patch?.capabilities === 'number') {
					rec.canRefresh = Boolean(patch.capabilities & TEST_CAPABILITY_REFRESH);
				}
				this.emitEvent('testControllerRegistered', {
					controllerId: rec.controllerId,
					label: rec.label,
					canRefresh: rec.canRefresh,
				});
			},
			$unregisterTestController: (controllerId: string): void => {
				this.recordCall('MainThreadTesting', '$unregisterTestController');
				this.testControllers.delete(controllerId);
				this.emitEvent('testControllerUnregistered', { controllerId });
			},
			$subscribeToDiffs: (): void => {
				this.recordCall('MainThreadTesting', '$subscribeToDiffs');
			},
			$unsubscribeFromDiffs: (): void => {
				this.recordCall('MainThreadTesting', '$unsubscribeFromDiffs');
			},
			$publishDiff: (controllerId: string, diff: Array<Record<string, any>>): void => {
				this.recordCall('MainThreadTesting', '$publishDiff');
				const ctrl = getOrCreateController(controllerId);
				const addedOrUpdated: WireTestItem[] = [];
				const removedIds: string[] = [];

				if (Array.isArray(diff)) {
					for (const op of diff) {
						if (!op || typeof op !== 'object') {
							continue;
						}
						if (op.op === TEST_DIFF_OP_ADD) {
							const rawItem = op.item?.item;
							if (!rawItem || typeof rawItem.extId !== 'string') {
								continue;
							}
							const extId: string = rawItem.extId;
							// Skip synthetic controller root node (extId === controllerId) from user-facing item list.
							if (extId === controllerId) {
								continue;
							}
							const sepIdx = extId.lastIndexOf(TEST_ID_DELIMITER);
							const localId = sepIdx >= 0 ? extId.slice(sepIdx + 1) : extId;
							const rawParent = sepIdx >= 0 ? extId.slice(0, sepIdx) : null;
							const parentId = rawParent && rawParent !== controllerId ? rawParent : null;
							const wire: WireTestItem = {
								id: extId,
								localId,
								label: typeof rawItem.label === 'string' ? rawItem.label : localId,
								parentId,
								uri: extractUriStringOrNull(rawItem.uri),
								range: extractRangeOrNull(rawItem.range),
								description: typeof rawItem.description === 'string' ? rawItem.description : null,
								busy: Boolean(rawItem.busy),
								error: extractMarkdownOrString(rawItem.error),
								sortText: typeof rawItem.sortText === 'string' ? rawItem.sortText : null,
								tags: Array.isArray(rawItem.tags)
									? rawItem.tags.filter((t: unknown): t is string => typeof t === 'string')
									: [],
							};
							ctrl.items.set(extId, wire);
							addedOrUpdated.push(wire);
						} else if (op.op === TEST_DIFF_OP_UPDATE) {
							const patch = op.item;
							if (!patch || typeof patch.extId !== 'string') {
								continue;
							}
							const existing = ctrl.items.get(patch.extId);
							if (!existing) {
								continue;
							}
							const pItem = patch.item;
							if (pItem && typeof pItem === 'object') {
								if (typeof pItem.label === 'string') existing.label = pItem.label;
								if (pItem.uri !== undefined) existing.uri = extractUriStringOrNull(pItem.uri);
								if (pItem.range !== undefined) existing.range = extractRangeOrNull(pItem.range);
								if (pItem.description !== undefined) {
									existing.description = typeof pItem.description === 'string' ? pItem.description : null;
								}
								if (typeof pItem.busy === 'boolean') existing.busy = pItem.busy;
								if (pItem.error !== undefined) existing.error = extractMarkdownOrString(pItem.error);
								if (pItem.sortText !== undefined) {
									existing.sortText = typeof pItem.sortText === 'string' ? pItem.sortText : null;
								}
								if (Array.isArray(pItem.tags)) {
									existing.tags = pItem.tags.filter((t: unknown): t is string => typeof t === 'string');
								}
							}
							addedOrUpdated.push({ ...existing });
						} else if (op.op === TEST_DIFF_OP_REMOVE) {
							const itemId = typeof op.itemId === 'string' ? op.itemId : '';
							if (!itemId) {
								continue;
							}
							const prefix = itemId + TEST_ID_DELIMITER;
							for (const key of [...ctrl.items.keys()]) {
								if (key === itemId || key.startsWith(prefix)) {
									ctrl.items.delete(key);
									removedIds.push(key);
								}
							}
						} else if (op.op === TEST_DIFF_OP_DOCUMENT_SYNCED) {
							// Document range sync acknowledged cleanly.
						}
					}
				}

				if (addedOrUpdated.length > 0 || removedIds.length > 0) {
					this.emitEvent('testItemsChanged', {
						controllerId,
						addedOrUpdated,
						removedIds,
					});
				}
			},
			$getCoverageDetails: async (): Promise<unknown[]> => {
				this.recordCall('MainThreadTesting', '$getCoverageDetails');
				return [];
			},
			$publishTestRunProfile: (config: Record<string, any>): void => {
				this.recordCall('MainThreadTesting', '$publishTestRunProfile');
				if (!config || typeof config.controllerId !== 'string' || typeof config.profileId !== 'number') {
					return;
				}
				const ctrl = getOrCreateController(config.controllerId);
				const profile: WireTestRunProfile = {
					controllerId: config.controllerId,
					profileId: config.profileId,
					label: typeof config.label === 'string' ? config.label : '',
					kind: mapTestProfileGroupToKind(config.group),
					isDefault: Boolean(config.isDefault),
					tag: typeof config.tag === 'string' ? config.tag : null,
					supportsContinuousRun: Boolean(config.supportsContinuousRun),
				};
				ctrl.profiles.set(profile.profileId, profile);
				this.emitEvent('testProfilePublished', { ...profile });
			},
			$updateTestRunConfig: (controllerId: string, configId: number, update: Record<string, any>): void => {
				this.recordCall('MainThreadTesting', '$updateTestRunConfig');
				const ctrl = this.testControllers.get(controllerId);
				const existing = ctrl?.profiles.get(configId);
				if (!existing) {
					return;
				}
				if (typeof update?.label === 'string') existing.label = update.label;
				if (update?.group !== undefined) existing.kind = mapTestProfileGroupToKind(update.group);
				if (typeof update?.isDefault === 'boolean') existing.isDefault = update.isDefault;
				if (update?.tag !== undefined) existing.tag = typeof update.tag === 'string' ? update.tag : null;
				if (typeof update?.supportsContinuousRun === 'boolean') {
					existing.supportsContinuousRun = update.supportsContinuousRun;
				}
				this.emitEvent('testProfilePublished', { ...existing });
			},
			$removeTestProfile: (controllerId: string, configId: number): void => {
				this.recordCall('MainThreadTesting', '$removeTestProfile');
				this.testControllers.get(controllerId)?.profiles.delete(configId);
				this.emitEvent('testProfileRemoved', { controllerId, profileId: configId });
			},
			$applyTestRunUpdates: (_controllerId: string, runId: string, updatesWrapper: unknown): void => {
				this.recordCall('MainThreadTesting', '$applyTestRunUpdates');
				const updates = updatesWrapper instanceof SerializableObjectWithBuffers
					? updatesWrapper.value
					: Array.isArray(updatesWrapper)
						? updatesWrapper
						: (updatesWrapper as { value?: unknown } | null)?.value;
				if (!Array.isArray(updates)) {
					return;
				}
				for (const rawUpdate of updates) {
					if (!rawUpdate || typeof rawUpdate !== 'object') {
						continue;
					}
					const u = rawUpdate as Record<string, any>;
					if (u.type === 'messages') {
						const msgText = extractTestMessageText(u.messages);
						if (msgText && typeof u.testId === 'string') {
							const msgKey = `${runId}:${u.testId}`;
							const prev = this.pendingTestMessages.get(msgKey);
							this.pendingTestMessages.set(msgKey, prev ? `${prev}\n${msgText}` : msgText);
						}
					} else if (u.type === 'state' && typeof u.testId === 'string') {
						emitTestStateUpdate(runId, String(u.taskId ?? ''), u.testId, Number(u.state ?? 0), u.duration);
					} else if (u.type === 'output') {
						emitTestRunOutput(runId, String(u.taskId ?? ''), u.output, u.location, u.testId);
					}
				}
			},
			$runTests: async (req: Record<string, any>): Promise<string> => {
				this.recordCall('MainThreadTesting', '$runTests');
				const firstTarget = Array.isArray(req?.targets) && req.targets.length > 0 ? req.targets[0] : null;
				if (!firstTarget || typeof firstTarget.controllerId !== 'string') {
					return `ext-run-${this.nextTestRunId++}`;
				}
				const res = await this.runExtensionTests({
					controllerId: firstTarget.controllerId,
					profileId: typeof firstTarget.profileId === 'number' ? firstTarget.profileId : 0,
					includeTestIds: Array.isArray(firstTarget.testIds) ? firstTarget.testIds : null,
					excludeTestIds: Array.isArray(req?.exclude) ? req.exclude : null,
				});
				return String(res.runId ?? '');
			},
			$addTestsToRun: (_controllerId: string, _runId: string, _tests: unknown[]): void => {
				this.recordCall('MainThreadTesting', '$addTestsToRun');
			},
			$updateTestStateInRun: (runId: string, taskId: string, testId: string, state: number, duration?: number): void => {
				this.recordCall('MainThreadTesting', '$updateTestStateInRun');
				emitTestStateUpdate(runId, taskId, testId, state, duration);
			},
			$appendTestMessagesInRun: (runId: string, _taskId: string, testId: string, messages: unknown[]): void => {
				this.recordCall('MainThreadTesting', '$appendTestMessagesInRun');
				const msgText = extractTestMessageText(messages);
				if (msgText) {
					const msgKey = `${runId}:${testId}`;
					const prev = this.pendingTestMessages.get(msgKey);
					this.pendingTestMessages.set(msgKey, prev ? `${prev}\n${msgText}` : msgText);
				}
			},
			$appendMessageToRun: (runId: string, _taskId: string, testId: string, message: unknown): void => {
				this.recordCall('MainThreadTesting', '$appendMessageToRun');
				const msgText = extractTestMessageText(message);
				if (msgText) {
					const msgKey = `${runId}:${testId}`;
					const prev = this.pendingTestMessages.get(msgKey);
					this.pendingTestMessages.set(msgKey, prev ? `${prev}\n${msgText}` : msgText);
				}
			},
			$appendOutputToRun: (runId: string, taskId: string, output: unknown, location?: unknown, testId?: string): void => {
				this.recordCall('MainThreadTesting', '$appendOutputToRun');
				emitTestRunOutput(runId, taskId, output, location, testId);
			},
			$appendOutputToRunV1: (runId: string, taskId: string, output: unknown, location?: unknown, testId?: string): void => {
				this.recordCall('MainThreadTesting', '$appendOutputToRunV1');
				emitTestRunOutput(runId, taskId, output, location, testId);
			},
			$appendCoverage: (_runId: string, _taskId: string, _coverage: unknown): void => {
				this.recordCall('MainThreadTesting', '$appendCoverage');
			},
			$startedTestRunTask: (_runId: string, _task: unknown): void => {
				this.recordCall('MainThreadTesting', '$startedTestRunTask');
			},
			$finishedTestRunTask: (_runId: string, _taskId: string): void => {
				this.recordCall('MainThreadTesting', '$finishedTestRunTask');
			},
			$startedExtensionTestRun: (req: Record<string, any>): void => {
				this.recordCall('MainThreadTesting', '$startedExtensionTestRun');
				const runId = typeof req?.id === 'string' ? req.id : `ext-run-${this.nextTestRunId++}`;
				const controllerId = typeof req?.controllerId === 'string' ? req.controllerId : '';
				const profileId = typeof req?.profile?.id === 'number' ? req.profile.id : null;
				const includeIds = Array.isArray(req?.include)
					? req.include.filter((s: unknown): s is string => typeof s === 'string')
					: [];
				const excludeIds = Array.isArray(req?.exclude)
					? req.exclude.filter((s: unknown): s is string => typeof s === 'string')
					: [];
				this.emitEvent('testRunStarted', {
					runId,
					controllerId,
					profileId,
					includeIds,
					excludeIds,
				});
			},
			$finishedExtensionTestRun: (runId: string): void => {
				this.recordCall('MainThreadTesting', '$finishedExtensionTestRun');
				this.emitEvent('testRunFinished', {
					runId: typeof runId === 'string' ? runId : '',
					controllerId: null,
					errors: [],
				});
			},
			$markTestRetired: (_testIds: string[] | undefined): void => {
				this.recordCall('MainThreadTesting', '$markTestRetired');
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

		const nodeMajor = Number.parseInt(process.versions.node.split('.')[0] ?? '', 10);
		if (!Number.isFinite(nodeMajor) || nodeMajor < 20) {
			throw new BridgeCodedError(
				'NODE_VERSION_UNSUPPORTED',
				`Node.js v${process.versions.node} (${process.execPath}) is too old for the Code OSS Extension Host; Node.js v20+ (v22+ recommended) is required.`
			);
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
		this.secretStorageFilePath = join(baseDir, 'secret-storage.json');
		this.loadStorage();
		this.loadSecretStorage();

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

		const locale = typeof params.uiLocale === 'string' && params.uiLocale.length <= 85 && /^[a-z]{2,8}(-[a-z0-9]{1,8})*$/i.test(params.uiLocale)
			? params.uiLocale.toLowerCase() : 'en';
		const manifestText = params.manifestLocalizations;
		const patchesFor = (path: string) => manifestText && Object.hasOwn(manifestText, path) ? manifestText[path] : undefined;
		const loadedProduction = prodPaths.map(p => loadExtensionDescription(p, false, patchesFor(p)));
		const loadedDevelopment = devPaths.map(p => loadExtensionDescription(p, true, patchesFor(p)));
		const loadedExtensions = [...loadedProduction, ...loadedDevelopment];
		const volar = loadedExtensions.find(e => ExtensionIdentifier.toKey(e.description.identifier) === 'vue.volar');
		const typescriptId = 'vscode.typescript-language-features';
		const bundledTypeScript = join(dirname(extHostScript), 'extensions', 'typescript-language-features');
		if (volar && !params.chatStageBProbe
			&& existsSync(join(volar.description.extensionLocation.fsPath, 'node_modules', 'vue-typescript-plugin-pack', 'index.js'))
			&& !loadedExtensions.some(e => ExtensionIdentifier.toKey(e.description.identifier) === typescriptId)
			&& existsSync(join(bundledTypeScript, 'package.json'))) {
			const builtin = loadExtensionDescription(bundledTypeScript, false);
			builtin.description = { ...builtin.description, isBuiltin: true };
			loadedExtensions.push(builtin);
		}
		if (!params.chatStageBProbe) {
			for (const [builtinId, dirName] of [['vscode.git-base', 'git-base'], ['vscode.git', 'git']] as const) {
				const bundledDir = join(dirname(extHostScript), 'extensions', dirName);
				if (!loadedExtensions.some(e => ExtensionIdentifier.toKey(e.description.identifier) === builtinId)
					&& existsSync(join(bundledDir, 'package.json'))) {
					const builtin = loadExtensionDescription(bundledDir, false);
					builtin.description = { ...builtin.description, isBuiltin: true };
					loadedExtensions.push(builtin);
				}
			}
		}
		if (params.initialGitState && typeof params.initialGitState === 'object') {
			this.gitState = params.initialGitState;
		}
		if (params.chatStageBProbe) {
			if (!__AWA_CHAT_STAGE_B__ || prodPaths.length || !loadedDevelopment.length || loadedDevelopment.some(e => !stageBDevelopmentExtension(e.description))) {
				throw new Error('Chat stage B requires a separate bundle and explicitly scoped development extensions');
			}
			this.chatStageBRequested = true;
			for (const e of loadedDevelopment) {
				const id = ExtensionIdentifier.toKey(e.description.identifier);
				const allow = id === 'openai.chatgpt' ? ['chatSessionsProvider', 'languageModelProxy'] : ['chatSessionsProvider', 'chatParticipantPrivate'];
				e.description = { ...e.description, enabledApiProposals: e.description.enabledApiProposals?.filter(p => allow.includes(p)) };
				e.implicitActivationEvents.push(...stageBActivationEvents(e.description));
			}
		}

		const probeProfile = dirname(dirname(baseDir));
		const preparedProbe = this.chatStageBRequested && basename(probeProfile).startsWith('awa-chat-stage-b-')
			&& baseDir === join(probeProfile, 'profile', 'host-data')
			&& existsSync(join(probeProfile, 'isolated-chat-stage-b'));
		const probeModelReport = preparedProbe && process.env.AWA_STAGE_B_MODEL_REPORT === join(probeProfile, 'model.ndjson')
			? process.env.AWA_STAGE_B_MODEL_REPORT : undefined;
		if (probeModelReport) {
			// The fixture is the only provider in this isolated host. Select it without account credentials.
			this.storageGlobal.set('openai.chatgpt', { 'use-copilot-auth-if-available': true, 'show-copilot-login-first': true });
		}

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
			registerLocalizationBundle(item.description, locale, this.localizationBundles);
			if (item.implicitActivationEvents.length > 0) {
				activationEventsMap[key] = item.implicitActivationEvents;
				for (const event of item.implicitActivationEvents) {
					if (event === 'onLanguage' || event.startsWith('onLanguage:')) this.pendingLanguageActivationEvents.add(event);
				}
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
		this.workspaceFolderUris = resolvedFolders.map(f => f.uri);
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
				appLanguage: locale,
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
						`Timed out after ${timeoutMs}ms waiting for Code OSS ExtensionHost handshake. stderr=${this.hostStderr.text()}`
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
								rpc.getProxy(ExtHostContext.ExtHostEditorTabs).$acceptEditorTabModel([
									{ groupId: 1, viewColumn: 0, isActive: true, tabs: [] },
								]);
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
									params.isWorkspaceTrusted === true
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
				// Keep host storage separate from the user's home. Only the automated probe
				// runs with a disposable profile and a minimal environment.
				const childEnv: NodeJS.ProcessEnv = this.chatStageBRequested
					? { PATH: process.env.PATH, HOME: baseDir, TMPDIR: baseDir, LANG: process.env.LANG || 'en_US.UTF-8',
						CODEX_HOME: join(preparedProbe ? probeProfile : baseDir, 'codex-home'),
						...(probeModelReport ? { AWA_STAGE_B_MODEL_REPORT: probeModelReport } : {}),
					}
					: { ...process.env };
				sanitizeProcessEnvironment(childEnv);
				removeDangerousEnvVariables(childEnv);
				writeExtHostConnection(new IPCExtHostConnection(socketPath), childEnv);
				const child = spawn(process.execPath, [extHostScript], {
					cwd: baseDir,
					env: childEnv,
					stdio: ['ignore', 'pipe', 'pipe'],
				});
				this.child = child;
				this.exitPromise = new Promise(resolveExit => {
					child.once('exit', (code, signal) => resolveExit({ code, signal }));
				});
				child.stdout?.setEncoding('utf8').on('data', (text: string) => this.hostStdout.append(text));
				child.stderr?.setEncoding('utf8').on('data', (text: string) => {
					this.hostStderr.append(text);
					try {
						process.stderr.write(text);
					} catch {
						// Ignore broken stderr pipe during shutdown.
					}
				});
				child.once('error', err => {
					clearTimeout(timer);
					rejectReady(err);
				});
				child.once('close', (code, signal) => {
					if (!this.initialized && !this.isShuttingDown) {
						clearTimeout(timer);
						const stderrText = this.hostStderr.text().trim();
						const stdoutText = this.hostStdout.text().trim();
						const details = stderrText
							? `stderr=${stderrText}`
							: stdoutText
								? `stdout=${stdoutText}`
								: 'stderr=<empty>';
						rejectReady(
							new Error(
								`Code OSS ExtensionHost exited prematurely during startup (code=${code}, signal=${signal}, node=v${process.versions.node}, execPath=${process.execPath}). ${details}`
							)
						);
						return;
					}
					if (this.initialized && !this.isShuttingDown && !this.disconnected) {
						this.disconnected = true;
						const stderrText = this.hostStderr.text().trim();
						const reason = stderrText
							? `Extension host process exited unexpectedly (code=${code}, signal=${signal}). stderr=${stderrText}`
							: `Extension host process exited unexpectedly (code=${code}, signal=${signal})`;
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
			observedMainThreadCalls: this.observedCalls,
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

	async activateByEvent(params: { activationEvent: string }): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const activationEvent = typeof params.activationEvent === 'string' ? params.activationEvent.trim() : '';
		if (!activationEvent) {
			return {
				activationEvent: '',
				activatedExtensions: Object.fromEntries(this.activatedExtensions.entries()),
			};
		}
		const extHostExt = rpc.getProxy(ExtHostContext.ExtHostExtensionService);
		this.pendingLanguageActivationEvents.delete(activationEvent);
		await extHostExt.$activateByEvent(activationEvent, ActivationKind.Normal);
		return {
			activationEvent,
			activatedExtensions: Object.fromEntries(this.activatedExtensions.entries()),
		};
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
				`Command '${command}' was not registered after activation. activationErrors=${JSON.stringify(this.activationErrors.snapshot())}`
			);
		}

		const result = await extHostCommands.$executeContributedCommand(command, ...args);
		return {
			command,
			result,
			registeredCommands: this.getPublicRegisteredCommands(),
			activatedExtensions: Object.fromEntries(this.activatedExtensions.entries()),
		};
	}

	private activateDocumentLanguages(rpc: RPCProtocol, documents: readonly IModelAddedData[]): void {
		if (!documents.length || !this.pendingLanguageActivationEvents.size) return;
		const service = rpc.getProxy(ExtHostContext.ExtHostExtensionService);
		const activate = (event: string) => {
			if (!this.pendingLanguageActivationEvents.delete(event)) return;
			// Do not block the document sync request: activation can call back into the workbench.
			void service.$activateByEvent(event, ActivationKind.Normal).catch(error => {
				if (!this.disconnected) this.unexpectedErrors.push(`Language activation '${event}': ${String(error)}`);
			});
		};
		for (const doc of documents) activate(`onLanguage:${doc.languageId}`);
		activate('onLanguage');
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
		this.activateDocumentLanguages(rpc, [model]);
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
				removedUris.push(nextDocs.get(key)?.uri ?? uri);
				nextDocs.delete(key);
			}
			delta.removedDocuments = removedUris;
		}

		if (params.addedDocuments && params.addedDocuments.length > 0) {
			const addedModels: IModelAddedData[] = [];
			for (const item of params.addedDocuments) {
				const internalUri = URI.parse(item.uri);
				const key = internalUri.toString();
				const uri = this.modifiedUris.get(key) ?? internalUri;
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
					documentUri: nextDocs.get(docKey)!.uri,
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
		if (delta.addedDocuments) this.activateDocumentLanguages(rpc, delta.addedDocuments);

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

	async grantWorkspaceTrust(): Promise<void> {
		const rpc = this.ensureConnectedRpc();
		await rpc.getProxy(ExtHostContext.ExtHostWorkspace).$onDidGrantWorkspaceTrust();
	}

	async updateWorkspaceFolders(params: { workspaceFolders?: WireWorkspaceFolderData[] }): Promise<{ count: number }> {
		const rpc = this.ensureConnectedRpc();
		const resolvedFolders: Array<{ uri: URI; name: string; index: number }> = [];
		if (Array.isArray(params.workspaceFolders)) {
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
		}
		this.workspaceFolderUris = resolvedFolders.map(f => f.uri);
		const hasWorkspace = resolvedFolders.length > 0;
		const workspaceData = hasWorkspace
			? {
					id: 'awacode-isolated-workspace',
					name: resolvedFolders.length === 1 ? resolvedFolders[0].name : 'workspace',
					transient: false,
					configuration: null,
					isUntitled: resolvedFolders.length > 1,
					folders: resolvedFolders,
				}
			: null;
		await rpc.getProxy(ExtHostContext.ExtHostWorkspace).$acceptWorkspaceData(workspaceData, WorkbenchMode.Editor);
		return { count: resolvedFolders.length };
	}

	private getPublicRegisteredCommands(): string[] {
		return [...this.registeredCommands].filter(id => !id.startsWith('_awacode.git.'));
	}

	async syncGitState(state: Record<string, unknown>): Promise<Record<string, unknown>> {
		this.gitState = state;
		if (this.rpc && this.registeredCommands.has('_awacode.git.didChangeState')) {
			try {
				const extHostCommands = this.rpc.getProxy(ExtHostContext.ExtHostCommands);
				await extHostCommands.$executeContributedCommand('_awacode.git.didChangeState', state);
			} catch {
				// Ignore transient delivery failures while shutting down or before git extension finishes activation.
			}
		}
		return { ok: true };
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

	async provideHover(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const hover = await extHostLang.$provideHover(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			undefined,
			CancellationToken.None
		);
		if (!hover) {
			return { hover: null };
		}
		try {
			const contents: string[] = [];
			if (Array.isArray(hover.contents)) {
				for (const item of hover.contents) {
					const text = extractMarkdownOrString(item);
					if (text !== null && text.length > 0) {
						contents.push(text);
					}
				}
			} else {
				const text = extractMarkdownOrString(hover.contents);
				if (text !== null && text.length > 0) {
					contents.push(text);
				}
			}
			if (contents.length === 0) {
				return { hover: null };
			}
			const range = hover.range
				? {
						startLineNumber: hover.range.startLineNumber,
						startColumn: hover.range.startColumn,
						endLineNumber: hover.range.endLineNumber,
						endColumn: hover.range.endColumn,
					}
				: null;
			return { hover: { contents, range } };
		} finally {
			if (typeof hover.id === 'number') {
				extHostLang.$releaseHover(params.handle, hover.id);
			}
		}
	}

	async provideDocumentFormattingEdits(params: {
		handle: number;
		uri: string;
		tabSize: number;
		insertSpaces: boolean;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const rawEdits = await extHostLang.$provideDocumentFormattingEdits(
			params.handle,
			uri,
			{
				tabSize: typeof params.tabSize === 'number' && params.tabSize > 0 ? params.tabSize : 4,
				insertSpaces: Boolean(params.insertSpaces),
			},
			CancellationToken.None
		);
		const edits: Array<{
			startLineNumber: number;
			startColumn: number;
			endLineNumber: number;
			endColumn: number;
			text: string;
		}> = [];
		if (Array.isArray(rawEdits)) {
			for (const edit of rawEdits) {
				if (!edit || !edit.range) continue;
				edits.push({
					startLineNumber: edit.range.startLineNumber,
					startColumn: edit.range.startColumn,
					endLineNumber: edit.range.endLineNumber,
					endColumn: edit.range.endColumn,
					text: typeof edit.text === 'string' ? edit.text : '',
				});
			}
		}
		return { edits };
	}

	async provideCodeActions(params: {
		handle: number;
		uri: string;
		startLineNumber: number;
		startColumn: number;
		endLineNumber: number;
		endColumn: number;
		only?: string | null;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const dto: ICodeActionListDto | undefined = await extHostLang.$provideCodeActions(
			params.handle,
			uri,
			{
				startLineNumber: params.startLineNumber,
				startColumn: params.startColumn,
				endLineNumber: params.endLineNumber,
				endColumn: params.endColumn,
			},
			{
				trigger: CODE_ACTION_TRIGGER_INVOKE,
				only: typeof params.only === 'string' && params.only.length > 0 ? params.only : undefined,
			},
			CancellationToken.None
		);
		if (!dto) {
			return { actions: [] };
		}
		try {
			const actions: Array<Record<string, unknown>> = [];
			for (const action of dto.actions ?? []) {
				if (!action) continue;
				const cmd = extractCommandWireForReleased(action.command);
				const edits: Array<{
					uri: string;
					startLineNumber: number;
					startColumn: number;
					endLineNumber: number;
					endColumn: number;
					text: string;
				}> = [];
				const rawWsEdits = action.edit?.edits;
				if (Array.isArray(rawWsEdits)) {
					for (const rawEntry of rawWsEdits) {
						const entry = rawEntry as Record<string, any>;
						if (!entry || !entry.resource || !entry.textEdit || !entry.textEdit.range) {
							continue;
						}
						const targetUri = URI.revive(entry.resource).toString();
						const r = entry.textEdit.range as IRange;
						edits.push({
							uri: targetUri,
							startLineNumber: r.startLineNumber,
							startColumn: r.startColumn,
							endLineNumber: r.endLineNumber,
							endColumn: r.endColumn,
							text: typeof entry.textEdit.text === 'string' ? entry.textEdit.text : '',
						});
					}
				}
				actions.push({
					title: typeof action.title === 'string' ? action.title : '',
					kind: typeof action.kind === 'string' && action.kind.length > 0 ? action.kind : null,
					isPreferred: Boolean(action.isPreferred),
					disabledReason: typeof action.disabled === 'string' && action.disabled.length > 0 ? action.disabled : null,
					commandId: cmd.commandId,
					commandTitle: cmd.commandTitle,
					commandArgumentsJson: cmd.commandArgumentsJson,
					edits,
				});
			}
			return { actions };
		} finally {
			if (typeof dto.cacheId === 'number') {
				extHostLang.$releaseCodeActions(params.handle, dto.cacheId);
			}
		}
	}

	async provideCompletionItems(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
		triggerCharacter?: string | null;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const triggerChar =
			typeof params.triggerCharacter === 'string' && params.triggerCharacter.length > 0
				? params.triggerCharacter
				: undefined;
		const dto: ISuggestResultDto | undefined = await extHostLang.$provideCompletionItems(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			{
				triggerKind: triggerChar ? COMPLETION_TRIGGER_CHARACTER : COMPLETION_TRIGGER_INVOKE,
				triggerCharacter: triggerChar,
			},
			CancellationToken.None
		);
		if (!dto) {
			return { isIncomplete: false, items: [] };
		}
		try {
			const rawItems: ISuggestDataDto[] = Array.isArray((dto as Record<string, any>)[SUGGEST_RESULT_COMPLETIONS])
				? ((dto as Record<string, any>)[SUGGEST_RESULT_COMPLETIONS] as ISuggestDataDto[])
				: [];
			const items: Array<Record<string, unknown>> = [];
			for (const raw of rawItems) {
				if (!raw || typeof raw !== 'object') continue;
				const rec = raw as Record<string, any>;
				const rawLabel = rec[SUGGEST_DATA_LABEL];
				let label = '';
				let labelDetail: string | null = null;
				if (typeof rawLabel === 'string') {
					label = rawLabel;
				} else if (rawLabel && typeof rawLabel === 'object') {
					label = typeof rawLabel.label === 'string' ? rawLabel.label : '';
					if (typeof rawLabel.detail === 'string' && rawLabel.detail.length > 0) {
						labelDetail = rawLabel.detail;
					} else if (typeof rawLabel.description === 'string' && rawLabel.description.length > 0) {
						labelDetail = rawLabel.description;
					}
				}
				const detail =
					typeof rec[SUGGEST_DATA_DETAIL] === 'string' && rec[SUGGEST_DATA_DETAIL].length > 0
						? rec[SUGGEST_DATA_DETAIL]
						: labelDetail;
				const kind = typeof rec[SUGGEST_DATA_KIND] === 'number' && Number.isInteger(rec[SUGGEST_DATA_KIND])
					? rec[SUGGEST_DATA_KIND]
					: 18;
				items.push({
					label,
					kind,
					detail,
					documentation: extractMarkdownOrString(rec[SUGGEST_DATA_DOCUMENTATION]),
					insertText: typeof rec[SUGGEST_DATA_INSERT_TEXT] === 'string' ? rec[SUGGEST_DATA_INSERT_TEXT] : null,
					filterText: typeof rec[SUGGEST_DATA_FILTER_TEXT] === 'string' ? rec[SUGGEST_DATA_FILTER_TEXT] : null,
					sortText: typeof rec[SUGGEST_DATA_SORT_TEXT] === 'string' ? rec[SUGGEST_DATA_SORT_TEXT] : null,
					preselect: Boolean(rec[SUGGEST_DATA_PRESELECT]),
				});
			}
			return {
				isIncomplete: Boolean((dto as Record<string, any>)[SUGGEST_RESULT_IS_INCOMPLETE]),
				items,
			};
		} finally {
			if (typeof dto.x === 'number') {
				extHostLang.$releaseCompletionItems(params.handle, dto.x);
			}
		}
	}

	private normalizeLocations(rawLocations: ILocationLinkDto[] | undefined): Array<{
		uri: string;
		startLineNumber: number;
		startColumn: number;
		endLineNumber: number;
		endColumn: number;
	}> {
		const locations: Array<{
			uri: string;
			startLineNumber: number;
			startColumn: number;
			endLineNumber: number;
			endColumn: number;
		}> = [];
		const list = Array.isArray(rawLocations) ? rawLocations : rawLocations ? [rawLocations] : [];
		for (const raw of list) {
			if (!raw || typeof raw !== 'object') continue;
			const rec = raw as Record<string, any>;
			const uriComp = rec.uri ?? rec.targetUri;
			const range = (rec.targetSelectionRange ?? rec.range ?? rec.targetRange) as IRange | undefined;
			if (!uriComp || !range) continue;
			locations.push({
				uri: URI.revive(uriComp as UriComponents).toString(),
				startLineNumber: range.startLineNumber,
				startColumn: range.startColumn,
				endLineNumber: range.endLineNumber,
				endColumn: range.endColumn,
			});
		}
		return locations;
	}

	async provideDefinition(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const rawLocations: ILocationLinkDto[] | undefined = await extHostLang.$provideDefinition(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			CancellationToken.None
		);
		return { locations: this.normalizeLocations(rawLocations) };
	}

	async provideTypeDefinition(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const rawLocations: ILocationLinkDto[] | undefined = await extHostLang.$provideTypeDefinition(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			CancellationToken.None
		);
		return { locations: this.normalizeLocations(rawLocations) };
	}

	async provideImplementation(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const rawLocations: ILocationLinkDto[] | undefined = await extHostLang.$provideImplementation(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			CancellationToken.None
		);
		return { locations: this.normalizeLocations(rawLocations) };
	}

	async provideDeclaration(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const rawLocations: ILocationLinkDto[] | undefined = await extHostLang.$provideDeclaration(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			CancellationToken.None
		);
		return { locations: this.normalizeLocations(rawLocations) };
	}

	async provideReferences(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
		includeDeclaration?: boolean;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const rawLocations: ILocationLinkDto[] | undefined = await extHostLang.$provideReferences(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			{ includeDeclaration: params.includeDeclaration !== false },
			CancellationToken.None
		);
		return { locations: this.normalizeLocations(rawLocations) };
	}

	async provideDocumentSymbols(params: {
		handle: number;
		uri: string;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const rawSymbols = (await extHostLang.$provideDocumentSymbols(
			params.handle,
			uri,
			CancellationToken.None
		)) as Array<Record<string, any>> | undefined;

		const mapSymbol = (sym: Record<string, any>, depth: number): Record<string, unknown> | null => {
			if (!sym || typeof sym !== 'object' || depth > 24) return null;
			const range = sym.range as IRange | undefined;
			const sel = (sym.selectionRange ?? sym.range) as IRange | undefined;
			if (!range || !sel) return null;
			const rawKind = typeof sym.kind === 'number' && Number.isInteger(sym.kind) ? sym.kind : 12;
			// Code OSS languages.SymbolKind is 0-based (File=0..TypeParameter=25); LSP SymbolKind is 1-based.
			const lspKind = Math.max(1, Math.min(26, rawKind + 1));
			const children: Array<Record<string, unknown>> = [];
			if (Array.isArray(sym.children)) {
				for (const child of sym.children) {
					const mapped = mapSymbol(child as Record<string, any>, depth + 1);
					if (mapped) children.push(mapped);
				}
			}
			return {
				name: typeof sym.name === 'string' ? sym.name : '',
				detail: typeof sym.detail === 'string' ? sym.detail : '',
				kind: lspKind,
				startLineNumber: range.startLineNumber,
				startColumn: range.startColumn,
				endLineNumber: range.endLineNumber,
				endColumn: range.endColumn,
				selectionStartLineNumber: sel.startLineNumber,
				selectionStartColumn: sel.startColumn,
				selectionEndLineNumber: sel.endLineNumber,
				selectionEndColumn: sel.endColumn,
				children,
			};
		};

		const symbols: Array<Record<string, unknown>> = [];
		if (Array.isArray(rawSymbols)) {
			for (const s of rawSymbols) {
				const mapped = mapSymbol(s, 0);
				if (mapped) symbols.push(mapped);
			}
		}
		return { symbols };
	}

	async provideSignatureHelp(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
		triggerCharacter?: string | null;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const triggerChar =
			typeof params.triggerCharacter === 'string' && params.triggerCharacter.length > 0
				? params.triggerCharacter
				: undefined;
		const dto = (await extHostLang.$provideSignatureHelp(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			{
				triggerKind: triggerChar ? 2 : 1,
				triggerCharacter: triggerChar,
				isRetrigger: false,
			},
			CancellationToken.None
		)) as Record<string, any> | undefined;

		if (!dto || !Array.isArray(dto.signatures) || dto.signatures.length === 0) {
			return { hasSignatureHelp: false, signatures: [], activeSignature: 0, activeParameter: 0 };
		}

		try {
			const signatures: Array<{ label: string; documentation: string | null; parameters: string[] }> = [];
			for (const sig of dto.signatures) {
				if (!sig || typeof sig !== 'object') continue;
				const label = typeof sig.label === 'string' ? sig.label : '';
				const doc = extractMarkdownOrString(sig.documentation);
				const parameters: string[] = [];
				if (Array.isArray(sig.parameters)) {
					for (const p of sig.parameters) {
						if (!p || typeof p !== 'object') continue;
						if (typeof p.label === 'string') {
							parameters.push(p.label);
						} else if (Array.isArray(p.label) && p.label.length === 2 &&
							typeof p.label[0] === 'number' && typeof p.label[1] === 'number') {
							parameters.push(label.slice(p.label[0], p.label[1]));
						}
					}
				}
				signatures.push({ label, documentation: doc, parameters });
			}
			return {
				hasSignatureHelp: signatures.length > 0,
				signatures,
				activeSignature: typeof dto.activeSignature === 'number' ? dto.activeSignature : 0,
				activeParameter: typeof dto.activeParameter === 'number' ? dto.activeParameter : 0,
			};
		} finally {
			if (typeof dto.id === 'number') {
				extHostLang.$releaseSignatureHelp(params.handle, dto.id);
			}
		}
	}

	async resolveRenameLocation(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const raw = (await extHostLang.$resolveRenameLocation(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			CancellationToken.None
		)) as Record<string, any> | undefined;

		if (!raw) {
			return { resolved: false };
		}
		if (typeof raw.rejectReason === 'string' && raw.rejectReason.length > 0) {
			return { resolved: true, canRename: false, rejectReason: raw.rejectReason };
		}
		const range = raw.range as IRange | undefined;
		return {
			resolved: true,
			canRename: Boolean(range),
			placeholder: typeof raw.text === 'string' ? raw.text : null,
			startLineNumber: range?.startLineNumber ?? params.lineNumber,
			startColumn: range?.startColumn ?? params.column,
			endLineNumber: range?.endLineNumber ?? params.lineNumber,
			endColumn: range?.endColumn ?? params.column,
		};
	}

	async provideRenameEdits(params: {
		handle: number;
		uri: string;
		lineNumber: number;
		column: number;
		newName: string;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const raw = (await extHostLang.$provideRenameEdits(
			params.handle,
			uri,
			{ lineNumber: params.lineNumber, column: params.column },
			params.newName,
			CancellationToken.None
		)) as Record<string, any> | undefined;

		if (!raw) {
			return { rejectReason: null, edits: [] };
		}
		if (typeof raw.rejectReason === 'string' && raw.rejectReason.length > 0) {
			return { rejectReason: raw.rejectReason, edits: [] };
		}
		const edits: Array<{
			uri: string;
			startLineNumber: number;
			startColumn: number;
			endLineNumber: number;
			endColumn: number;
			text: string;
		}> = [];
		if (Array.isArray(raw.edits)) {
			for (const entry of raw.edits) {
				if (!entry || typeof entry !== 'object' || !entry.resource || !entry.textEdit?.range) continue;
				const r = entry.textEdit.range as IRange;
				edits.push({
					uri: URI.revive(entry.resource as UriComponents).toString(),
					startLineNumber: r.startLineNumber,
					startColumn: r.startColumn,
					endLineNumber: r.endLineNumber,
					endColumn: r.endColumn,
					text: typeof entry.textEdit.text === 'string' ? entry.textEdit.text : '',
				});
			}
		}
		return { rejectReason: null, edits };
	}

	async provideCodeLenses(params: {
		handle: number;
		uri: string;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const dto: ICodeLensListDto | undefined = await extHostLang.$provideCodeLenses(
			params.handle,
			uri,
			CancellationToken.None
		);
		if (!dto) {
			return { lenses: [] };
		}
		try {
			const lenses: Array<Record<string, unknown>> = [];
			for (const rawLens of dto.lenses ?? []) {
				if (!rawLens || !rawLens.range) continue;
				let effective = rawLens;
				if (!effective.command && effective.cacheId) {
					try {
						const resolved = await extHostLang.$resolveCodeLens(params.handle, effective, CancellationToken.None);
						if (resolved) {
							effective = resolved;
						}
					} catch {
						// Ignore resolve errors for individual lenses.
					}
				}
				const cmd = extractCommandWireForReleased(effective.command);
				lenses.push({
					startLineNumber: effective.range.startLineNumber,
					startColumn: effective.range.startColumn,
					endLineNumber: effective.range.endLineNumber,
					endColumn: effective.range.endColumn,
					commandId: cmd.commandId,
					commandTitle: cmd.commandTitle,
					commandArgumentsJson: cmd.commandArgumentsJson,
				});
			}
			return { lenses };
		} finally {
			if (typeof dto.cacheId === 'number') {
				extHostLang.$releaseCodeLenses(params.handle, dto.cacheId);
			}
		}
	}

	async provideInlayHints(params: {
		handle: number;
		uri: string;
		startLineNumber: number;
		startColumn: number;
		endLineNumber: number;
		endColumn: number;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const dto: IInlayHintsDto | undefined = await extHostLang.$provideInlayHints(
			params.handle,
			uri,
			{
				startLineNumber: params.startLineNumber,
				startColumn: params.startColumn,
				endLineNumber: params.endLineNumber,
				endColumn: params.endColumn,
			},
			CancellationToken.None
		);
		if (!dto) {
			return { hints: [] };
		}
		try {
			const hints: Array<Record<string, unknown>> = [];
			for (const hint of dto.hints ?? []) {
				if (!hint || !hint.position) continue;
				let label = '';
				let partTooltip: string | null = null;
				if (typeof hint.label === 'string') {
					label = hint.label;
				} else if (Array.isArray(hint.label)) {
					const labelParts: string[] = [];
					const tooltipParts: string[] = [];
					for (const part of hint.label) {
						if (!part || typeof part !== 'object') continue;
						const partRec = part as { label?: unknown; value?: unknown; tooltip?: unknown };
						if (typeof partRec.label === 'string') {
							labelParts.push(partRec.label);
						} else if (typeof partRec.value === 'string') {
							labelParts.push(partRec.value);
						}
						const pt = extractMarkdownOrString(partRec.tooltip);
						if (pt) tooltipParts.push(pt);
					}
					label = labelParts.join('');
					if (tooltipParts.length > 0) {
						partTooltip = tooltipParts.join('\n');
					}
				}
				const tooltip = extractMarkdownOrString(hint.tooltip) ?? partTooltip;
				hints.push({
					lineNumber: hint.position.lineNumber,
					column: hint.position.column,
					label,
					kind: typeof hint.kind === 'number' && Number.isInteger(hint.kind) ? hint.kind : 0,
					tooltip,
					paddingLeft: Boolean(hint.paddingLeft),
					paddingRight: Boolean(hint.paddingRight),
				});
			}
			return { hints };
		} finally {
			if (typeof dto.cacheId === 'number') {
				extHostLang.$releaseInlayHints(params.handle, dto.cacheId);
			}
		}
	}

	async provideDocumentSemanticTokens(params: {
		handle: number;
		uri: string;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const extHostLang = rpc.getProxy(ExtHostContext.ExtHostLanguageFeatures);
		const uri = URI.parse(params.uri);
		const raw = await extHostLang.$provideDocumentSemanticTokens(
			params.handle,
			uri,
			null,
			CancellationToken.None
		);
		if (!raw || !raw.buffer || raw.buffer.byteLength < 12) {
			return { data: [], resultId: null };
		}

		const view = new DataView(raw.buffer.buffer, raw.buffer.byteOffset, raw.buffer.byteLength);
		const resultId = view.getUint32(0, true);
		const encodedType = view.getUint32(4, true);
		try {
			if (encodedType !== 1 /* Full */) {
				return { data: [], resultId: String(resultId) };
			}
			const count = view.getUint32(8, true);
			const maxCount = Math.floor((raw.buffer.byteLength - 12) / 4);
			const safeCount = Math.min(count, maxCount);
			const data: number[] = new Array(safeCount);
			for (let i = 0; i < safeCount; i++) {
				data[i] = view.getUint32(12 + i * 4, true);
			}
			return { data, resultId: String(resultId) };
		} finally {
			try {
				extHostLang.$releaseDocumentSemanticTokens(params.handle, resultId);
			} catch {
				// Best-effort cache cleanup on extension host.
			}
		}
	}

	async runExtensionTests(params: {
		controllerId: string;
		profileId: number;
		includeTestIds?: string[] | null;
		excludeTestIds?: string[] | null;
	}): Promise<Record<string, unknown>> {
		const rpc = this.ensureConnectedRpc();
		const controllerId = typeof params.controllerId === 'string' ? params.controllerId : '';
		if (!controllerId) {
			throw new BridgeCodedError('INVALID_TEST_CONTROLLER_ID', 'controllerId is required.');
		}
		const profileId = typeof params.profileId === 'number' && Number.isInteger(params.profileId)
			? params.profileId
			: 0;
		const extHostTesting = rpc.getProxy(ExtHostContext.ExtHostTesting);
		await extHostTesting.$syncTests();

		const ctrl = this.testControllers.get(controllerId);
		const resolveTestId = (rawId: string): string => {
			if (rawId === controllerId || rawId.includes(TEST_ID_DELIMITER)) {
				return rawId;
			}
			if (ctrl) {
				if (ctrl.items.has(rawId)) {
					return rawId;
				}
				const directChild = `${controllerId}${TEST_ID_DELIMITER}${rawId}`;
				if (ctrl.items.has(directChild)) {
					return directChild;
				}
				for (const item of ctrl.items.values()) {
					if (item.localId === rawId) {
						return item.id;
					}
				}
			}
			return `${controllerId}${TEST_ID_DELIMITER}${rawId}`;
		};

		const rawIncludes = Array.isArray(params.includeTestIds)
			? params.includeTestIds.filter((s): s is string => typeof s === 'string' && s.length > 0)
			: [];
		const testIds = rawIncludes.length > 0 ? rawIncludes.map(resolveTestId) : [controllerId];
		const excludeExtIds = Array.isArray(params.excludeTestIds)
			? params.excludeTestIds
					.filter((s): s is string => typeof s === 'string' && s.length > 0)
					.map(resolveTestId)
			: [];

		const runId = `ext-run-${this.nextTestRunId++}`;
		this.emitEvent('testRunStarted', {
			runId,
			controllerId,
			profileId,
			includeIds: testIds,
			excludeIds: excludeExtIds,
		});

		const results = await extHostTesting.$runControllerTests(
			[
				{
					runId,
					controllerId,
					profileId,
					testIds,
					excludeExtIds,
				},
			],
			CancellationToken.None
		);

		const errors: string[] = [];
		if (Array.isArray(results)) {
			for (const r of results) {
				if (r && typeof r.error === 'string' && r.error.length > 0) {
					errors.push(r.error);
				}
			}
		}

		this.emitEvent('testRunFinished', {
			runId,
			controllerId,
			errors,
		});

		return {
			runId,
			controllerId,
			profileId,
			errors,
		};
	}

	getDiagnostics(): Record<string, unknown> {
		return {
			protocolVersion: PROTOCOL_VERSION,
			generation: this.generation,
			capabilities: [...BRIDGE_CAPABILITIES],
			hostPid: this.child?.pid ?? null,
			disconnected: this.disconnected,
			registeredCommands: this.getPublicRegisteredCommands(),
			statusBarEntryCount: this.statusBarEntries.size,
			registeredTreeViews: [...this.registeredTreeViews.keys()],
			activeProgressCount: this.activeProgress.size,
			outputChannelCount: this.outputChannelsById.size,
			languageFeatureCount: this.languageFeatureRegistrations.size,
			decorationTypeCount: this.decorationTypes.size,
			terminalCount: this.terminalsByNumericId.size,
			testControllerCount: this.testControllers.size,
			registeredDebugTypes: [...this.registeredDebugTypes],
			syncedDocuments: [...this.syncedDocuments.values()].map(d => ({
				uri: d.uriString,
				versionId: d.versionId,
				isDirty: d.isDirty,
			})),
			syncedEditors: [...this.syncedEditors.values()],
			activeEditorId: this.activeEditorId,
			configurationDefaultKeys: [...this.configurationDefaultKeys],
			activatedExtensions: Object.fromEntries(this.activatedExtensions.entries()),
			activationErrors: this.activationErrors.snapshot(),
			runtimeErrors: this.runtimeErrors.snapshot(),
			unexpectedErrors: this.unexpectedErrors.snapshot(),
			rejectedWorkspaceEdits: this.rejectedWorkspaceEdits.snapshot(),
			observedMainThreadCalls: this.observedCalls,
			unsupportedMainThreadCalls: [...this.unsupportedCalls],
			startupRegistrations: this.startupRegistrations.snapshot(),
			performanceMarksReceived: this.performanceMarksReceived,
			consoleEntries: this.consoleEntries.snapshot(),
			hostStdout: this.hostStdout.text(),
			hostStderr: this.hostStderr.text(),
			droppedDiagnostics: {
				activationErrors: this.activationErrors.dropped,
				runtimeErrors: this.runtimeErrors.dropped,
				unexpectedErrors: this.unexpectedErrors.dropped,
				rejectedWorkspaceEdits: this.rejectedWorkspaceEdits.dropped,
				startupRegistrations: this.startupRegistrations.dropped,
				consoleEntries: this.consoleEntries.dropped,
				hostStdout: this.hostStdout.dropped,
				hostStderr: this.hostStderr.dropped,
			},
		};
	}

	async shutdown(): Promise<Record<string, unknown>> {
		for (const watcher of this.watchers.values()) watcher.close();
		this.watchers.clear();
		for (const [, receipt] of [...this.webviewReceipts]) receipt.finish(false);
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
			activationErrors: this.activationErrors.snapshot(),
			runtimeErrors: this.runtimeErrors.snapshot(),
			unexpectedErrors: this.unexpectedErrors.snapshot(),
			rejectedWorkspaceEdits: this.rejectedWorkspaceEdits.snapshot(),
			unsupportedMainThreadCalls: [...this.unsupportedCalls],
			observedMainThreadCalls: this.observedCalls,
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
			case 'grantWorkspaceTrust':
				await session.grantWorkspaceTrust();
				result = {};
				break;
			case 'updateWorkspaceFolders':
				result = await session.updateWorkspaceFolders(
					(req.params ?? {}) as unknown as { workspaceFolders?: WireWorkspaceFolderData[] }
				);
				break;
			case 'syncConfigurationChanged':
				result = await session.syncConfigurationChanged(
					(req.params ?? {}) as unknown as {
						configuration: WireConfigurationSnapshot;
						change?: WireConfigurationChange | null;
					}
				);
				break;
			case 'syncGitState':
				result = await session.syncGitState((req.params ?? {}) as Record<string, unknown>);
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
			case 'editorTabs/sync':
				session.syncEditorTabs((req.params as unknown as { groups: WireEditorGroup[] }).groups);
				result = {};
				break;
			case 'chatStageB':
				result = await session.chatStageBRequest((req.params ?? {}) as { action?: string; type?: string; uri?: string; knownRevision?: number });
				break;
			case 'webview/action':
				await session.webviewAction(req.params as unknown as WebviewAction);
				result = {};
				break;
			case 'treeView/getChildren':
				result = await session.treeViewGetChildren(
					(req.params ?? {}) as unknown as { treeViewId: string; parentHandle?: string | null }
				);
				break;
			case 'progress/cancel':
				result = await session.progressCancel((req.params ?? {}) as unknown as { handle: number });
				break;
			case 'provideHover':
				result = await session.provideHover(
					(req.params ?? {}) as unknown as { handle: number; uri: string; lineNumber: number; column: number }
				);
				break;
			case 'provideDocumentFormattingEdits':
				result = await session.provideDocumentFormattingEdits(
					(req.params ?? {}) as unknown as { handle: number; uri: string; tabSize: number; insertSpaces: boolean }
				);
				break;
			case 'provideCodeActions':
				result = await session.provideCodeActions(
					(req.params ?? {}) as unknown as {
						handle: number;
						uri: string;
						startLineNumber: number;
						startColumn: number;
						endLineNumber: number;
						endColumn: number;
						only?: string | null;
					}
				);
				break;
			case 'provideCompletionItems':
				result = await session.provideCompletionItems(
					(req.params ?? {}) as unknown as {
						handle: number;
						uri: string;
						lineNumber: number;
						column: number;
						triggerCharacter?: string | null;
					}
				);
				break;
			case 'provideDefinition':
				result = await session.provideDefinition(
					(req.params ?? {}) as unknown as { handle: number; uri: string; lineNumber: number; column: number }
				);
				break;
			case 'provideTypeDefinition':
				result = await session.provideTypeDefinition(
					(req.params ?? {}) as unknown as { handle: number; uri: string; lineNumber: number; column: number }
				);
				break;
			case 'provideImplementation':
				result = await session.provideImplementation(
					(req.params ?? {}) as unknown as { handle: number; uri: string; lineNumber: number; column: number }
				);
				break;
			case 'provideDeclaration':
				result = await session.provideDeclaration(
					(req.params ?? {}) as unknown as { handle: number; uri: string; lineNumber: number; column: number }
				);
				break;
			case 'provideReferences':
				result = await session.provideReferences(
					(req.params ?? {}) as unknown as {
						handle: number;
						uri: string;
						lineNumber: number;
						column: number;
						includeDeclaration?: boolean;
					}
				);
				break;
			case 'provideDocumentSymbols':
				result = await session.provideDocumentSymbols(
					(req.params ?? {}) as unknown as { handle: number; uri: string }
				);
				break;
			case 'provideSignatureHelp':
				result = await session.provideSignatureHelp(
					(req.params ?? {}) as unknown as {
						handle: number;
						uri: string;
						lineNumber: number;
						column: number;
						triggerCharacter?: string | null;
					}
				);
				break;
			case 'resolveRenameLocation':
				result = await session.resolveRenameLocation(
					(req.params ?? {}) as unknown as { handle: number; uri: string; lineNumber: number; column: number }
				);
				break;
			case 'provideRenameEdits':
				result = await session.provideRenameEdits(
					(req.params ?? {}) as unknown as {
						handle: number;
						uri: string;
						lineNumber: number;
						column: number;
						newName: string;
					}
				);
				break;
			case 'provideCodeLenses':
				result = await session.provideCodeLenses((req.params ?? {}) as unknown as { handle: number; uri: string });
				break;
			case 'provideInlayHints':
				result = await session.provideInlayHints(
					(req.params ?? {}) as unknown as {
						handle: number;
						uri: string;
						startLineNumber: number;
						startColumn: number;
						endLineNumber: number;
						endColumn: number;
					}
				);
				break;
			case 'activateByEvent':
				result = await session.activateByEvent(
					(req.params ?? {}) as unknown as { activationEvent: string }
				);
				break;
			case 'provideDocumentSemanticTokens':
				result = await session.provideDocumentSemanticTokens(
					(req.params ?? {}) as unknown as {
						handle: number;
						uri: string;
					}
				);
				break;
			case 'runExtensionTests':
				result = await session.runExtensionTests(
					(req.params ?? {}) as unknown as {
						controllerId: string;
						profileId: number;
						includeTestIds?: string[] | null;
						excludeTestIds?: string[] | null;
					}
				);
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
