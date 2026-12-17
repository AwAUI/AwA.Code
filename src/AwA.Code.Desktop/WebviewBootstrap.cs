using System.Text.Json;

namespace AwA.Code.Desktop;

/// <summary>Page-side half of the pinned Code OSS webview message protocol.</summary>
internal static class WebviewBootstrap
{
    internal static string Create(string? state, WebviewTheme theme, bool binary, bool sidebar) =>
        Script + "('" + JsonEncodedText.Encode(state ?? "").ToString() + "'," +
        theme.Packet + "," + (binary ? "true" : "false") + "," + (sidebar ? "true" : "false") + ");";

    private const string Script = """
        ((saved, theme, binary, sidebar) => {
          if (window !== window.top || window.acquireVsCodeApi) return;
          const port = window.awaui;
          let state = saved ? JSON.parse(saved) : undefined;
          let acquired = false;
          const send = value => port.postMessage(JSON.stringify(value));
          // Indexes are WebviewMessageArrayBufferViewType in extHost.protocol.ts.
          const types = [null, Int8Array, Uint8Array, Uint8ClampedArray, Int16Array, Uint16Array,
            Int32Array, Uint32Array, Float32Array, Float64Array, globalThis.BigInt64Array, globalThis.BigUint64Array];
          function encode(buffer) {
            const data = new Uint8Array(buffer);
            let text = '';
            for (let i = 0; i < data.length; i += 8192)
              text += String.fromCharCode(...data.subarray(i, i + 8192));
            return btoa(text);
          }
          // A plain loop avoids Uint8Array.from's per-byte iterator and callback on large transfers.
          function decode(base64) {
            const text = atob(base64);
            const data = new Uint8Array(text.length);
            for (let i = 0; i < text.length; i++) data[i] = text.charCodeAt(i);
            return data.buffer;
          }
          function postMessage(value) {
            const buffers = [];
            const message = JSON.stringify(value, (_, v) => {
              if (!binary || !(v instanceof ArrayBuffer || ArrayBuffer.isView(v))) return v;
              const buffer = v instanceof ArrayBuffer ? v : v.buffer;
              let index = buffers.indexOf(buffer);
              if (index < 0) index = buffers.push(buffer) - 1;
              const ref = { $$vscode_array_buffer_reference$$: true, index };
              if (v !== buffer) {
                const type = types.indexOf(v.constructor);
                if (type < 1) return v;
                ref.view = { type, byteOffset: v.byteOffset, byteLength: v.byteLength };
              }
              return ref;
            });
            if (message !== undefined) send({ action: 'message', message, buffers: buffers.map(encode) });
          }
          Object.defineProperty(window, 'acquireVsCodeApi', { value: () => {
            if (acquired) throw Error('An instance of the VS Code API has already been acquired');
            acquired = true;
            return Object.freeze({ postMessage, getState: () => state,
              setState(value) { send({ action: 'state', value }); return state = value; } });
          }});
          function applyTheme() {
            const root = document.documentElement;
            if (!root) return;
            const { id, kind, styles } = theme;
            for (const [key, value] of Object.entries(styles)) root.style.setProperty('--vscode-' + key, value);
            if (kind !== 'vscode-high-contrast') {
              root.style.removeProperty('--vscode-contrastBorder');
              root.style.removeProperty('--vscode-contrastActiveBorder');
            }
            root.style.colorScheme = kind === 'vscode-light' ? 'light' : 'dark';
            root.style.color = styles.foreground;
            root.style.backgroundColor = styles[sidebar ? 'sideBar-background' : 'editor-background'];
            const body = document.body;
            if (body) {
              body.classList.remove('vscode-dark', 'vscode-light', 'vscode-high-contrast', 'vscode-high-contrast-light');
              body.classList.add(kind);
              body.dataset.vscodeThemeKind = kind;
              body.dataset.vscodeThemeId = id;
              body.dataset.vscodeThemeName = id;
            }
          }
          applyTheme();
          function optimizeWebKitScrolling() {
            if (!window.webkit?.messageHandlers?.awaui) return;
            for (const el of [document.documentElement, document.body]) {
              if (!el) continue;
              const att = getComputedStyle(el).backgroundAttachment;
              if (att && att.includes('fixed'))
                el.style.setProperty('background-attachment', att.replace(/\bfixed\b/g, 'scroll'), 'important');
            }
          }
          document.addEventListener('DOMContentLoaded', () => { applyTheme(); optimizeWebKitScrolling(); }, { once: true });
          window.addEventListener('pointerdown', () => send({ action: 'pointerDown' }), { capture: true, passive: true });
          port.addEventListener(raw => {
            const packet = JSON.parse(raw);
            if (packet.action === 'theme') {
              theme = packet;
              applyTheme();
              send({ action: 'themeApplied', id: theme.id });
              return;
            }
            if (packet.action !== 'post') return;
            const buffers = packet.buffers.map(decode);
            const data = JSON.parse(packet.message, (_, ref) => {
              if (!ref?.$$vscode_array_buffer_reference$$ || !buffers[ref.index]) return ref;
              const buffer = buffers[ref.index];
              if (!ref.view) return buffer;
              const ctor = types[ref.view.type];
              return new ctor(buffer, ref.view.byteOffset, ref.view.byteLength / ctor.BYTES_PER_ELEMENT);
            });
            // Use a browser MessageEvent with real source and origin, as the Code OSS renderer does.
            window.postMessage(data, '*');
            send({ action: 'receipt', sequence: packet.sequence });
          });
          window.addEventListener('load', () => { optimizeWebKitScrolling(); send({ action: 'ready' }); }, { once: true });
        })
        """;
}
