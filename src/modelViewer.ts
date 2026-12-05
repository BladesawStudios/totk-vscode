import * as vscode from 'vscode';
import * as fs from 'fs';
import * as path from 'path';
import { runBridgeJsonAsync } from './bridge';
import { getDiskArchivePath, getLocatorInsideDiskArchive, isPathInsideArchive, isTxtgFile } from './archives';
import { logger } from './logger';
import { DumpTreeItem, toDumpUri } from './dumpTree';
import { toSarcUri } from './archiveTree';
import { isEditableFile, toTotkDiskUri } from './editableFiles';
import { resolveRomfsPath } from './romfs';

/**
 * The model viewer: a BFRES (`.bfres`, `.bfres.zs`, Tears of the Kingdom's MeshCodec `.bfres.mc`, or a plugin's model
 * compression) drawn on the left, with what the file holds listed on the right, laid out like the texture viewer.
 * The host decodes the geometry and textures (`read-model`, `model-textures`); the webview only draws them.
 */

interface ModelInfo {
    name: string;
    platform: string;
    version: string;
    compression: string;
    storedSize: number;
    bfresSize: number;
    geometryPath: string;
    [key: string]: unknown;
}

interface ModelTextures {
    textures: Record<string, string>;
    missing: Record<string, string>;
}

/** `model-textures ... all`: every texture as a thumbnail, with what it is and who uses it. */
interface TextureDetails {
    source: 'txtg' | 'bntx' | 'missing';
    path?: string;
    /** Found in the mod's own romfs, not the game dump's. */
    mod?: boolean;
    romfsPath?: string;
    width?: number;
    height?: number;
    format?: string;
    mips?: number;
    layers?: number;
    albedo: boolean;
    uses: { material: string; sampler: string }[];
}

interface AllModelTextures extends ModelTextures {
    order: string[];
    details: Record<string, TextureDetails>;
}

interface Location {
    archive: string;
    inner: string;
}

const HOST_MISSING = 'The TKVSC host is not available for this platform. Reinstall the extension for your platform or build it from host/ (see host/README.md).';

function locate(uri: vscode.Uri): Location {
    const fsPath = uri.fsPath;
    if (!isPathInsideArchive(fsPath)) {
        return { archive: fsPath, inner: '' };
    }
    const archive = getDiskArchivePath(fsPath);
    return archive === fsPath ? { archive, inner: '' } : { archive, inner: getLocatorInsideDiskArchive(fsPath, archive) };
}

function isReadOnly(uri: vscode.Uri): boolean {
    return uri.scheme === 'totk-dump' || uri.scheme === 'sarc-dump';
}

/**
 * Opens a BFRES's texture pattern animations as YAML in the text editor, rather than in this viewer: the companion
 * `Prefix.anim` file at `diskPath`, or else the open file itself. A file in the game dump opens read-only, as there.
 */
async function openPatternsText(diskPath: string | undefined, self: vscode.Uri): Promise<void> {
    let target: vscode.Uri;
    if (diskPath) {
        const romfs = resolveRomfsPath();
        const relative = romfs ? path.relative(romfs, diskPath) : '';
        const inDump = romfs !== '' && relative !== '' && !relative.startsWith('..') && !path.isAbsolute(relative);
        target = inDump ? toDumpUri(vscode.Uri.file(diskPath)) : toTotkDiskUri(vscode.Uri.file(diskPath));
    } else {
        target = self.scheme === 'file' ? toTotkDiskUri(self) : self;
    }
    await vscode.commands.executeCommand('vscode.openWith', target, 'default');
}

// A plain Uint8Array over its own ArrayBuffer: a Node Buffer may not survive postMessage as bytes.
async function readAndDelete(file: string): Promise<Uint8Array> {
    try {
        const data = await fs.promises.readFile(file);
        const bytes = new Uint8Array(data.byteLength);
        bytes.set(data);
        return bytes;
    } finally {
        fs.promises.unlink(file).catch(() => undefined);
    }
}

export class ModelViewerProvider implements vscode.CustomReadonlyEditorProvider {
    static readonly viewType = 'totk-editor.modelViewer';

    public static register(
        context: vscode.ExtensionContext,
        getHost: () => string,
        getBridgeEnv: () => NodeJS.ProcessEnv,
    ): vscode.Disposable {
        return vscode.window.registerCustomEditorProvider(
            ModelViewerProvider.viewType,
            new ModelViewerProvider(getHost, getBridgeEnv),
            { webviewOptions: { retainContextWhenHidden: true }, supportsMultipleEditorsPerDocument: true },
        );
    }

    private constructor(
        private readonly getHost: () => string,
        private readonly getBridgeEnv: () => NodeJS.ProcessEnv,
    ) { }

    openCustomDocument(uri: vscode.Uri): vscode.CustomDocument {
        return { uri, dispose: () => { } };
    }

    async resolveCustomEditor(document: vscode.CustomDocument, panel: vscode.WebviewPanel): Promise<void> {
        const uri = document.uri;
        const readOnly = isReadOnly(uri);
        panel.webview.options = { enableScripts: true };
        panel.webview.html = buildHtml(path.basename(uri.fsPath), readOnly, isEditableFile(uri.fsPath));

        let disposed = false;
        // The model's companion Prefix.anim file, which holds its texture pattern animations.
        let animPath: string | undefined;
        panel.onDidDispose(() => { disposed = true; });

        const load = async (): Promise<void> => {
            const hostExe = this.getHost();
            if (!hostExe) {
                void panel.webview.postMessage({ type: 'error', message: HOST_MISSING });
                return;
            }
            const where = locate(uri);
            const args = where.inner ? [where.archive, where.inner] : [where.archive];
            try {
                const info = await runBridgeJsonAsync<ModelInfo>(hostExe, ['read-model', ...args], undefined, this.getBridgeEnv());
                animPath = typeof info.animPath === 'string' ? info.animPath : undefined;
                const geometry = await readAndDelete(info.geometryPath);
                if (disposed) {
                    return;
                }
                await panel.webview.postMessage({ type: 'model', info, geometry });
            } catch (e) {
                void panel.webview.postMessage({ type: 'error', message: e instanceof Error ? e.message : String(e) });
                return;
            }

            // Textures come second, so the shapes show while the textures decode.
            try {
                const result = await runBridgeJsonAsync<ModelTextures>(hostExe, ['model-textures', ...args], undefined, this.getBridgeEnv());
                const textures: Record<string, Uint8Array> = {};
                for (const [name, file] of Object.entries(result.textures)) {
                    textures[name] = await readAndDelete(file);
                }
                if (!disposed) {
                    await panel.webview.postMessage({ type: 'textures', textures, missing: result.missing });
                }
            } catch (e) {
                logger.debug(`Model textures failed for ${uri.fsPath}: ${e instanceof Error ? e.message : String(e)}`);
                if (!disposed) {
                    void panel.webview.postMessage({ type: 'textures', textures: {}, missing: {}, error: e instanceof Error ? e.message : String(e) });
                }
            }
        };

        // The grid's textures, read when the Textures tab is first opened; the files a tile can open.
        let texturePaths: Record<string, string> = {};
        // Those found in the mod's own romfs, which open as the project's files rather than the dump's.
        let modTextures = new Set<string>();
        const loadAll = async (): Promise<void> => {
            const hostExe = this.getHost();
            if (!hostExe) {
                return;
            }
            const where = locate(uri);
            try {
                const result = await runBridgeJsonAsync<AllModelTextures>(
                    hostExe, ['model-textures', where.archive, where.inner, 'all'], undefined, this.getBridgeEnv());
                const thumbnails: Record<string, Uint8Array> = {};
                for (const [name, file] of Object.entries(result.textures)) {
                    thumbnails[name] = await readAndDelete(file);
                }
                texturePaths = {};
                modTextures = new Set();
                for (const [name, details] of Object.entries(result.details)) {
                    if (details.path) {
                        texturePaths[name] = details.path;
                    }
                    if (details.mod) {
                        modTextures.add(name);
                    }
                }
                if (!disposed) {
                    await panel.webview.postMessage({ type: 'allTextures', order: result.order, details: result.details, thumbnails, missing: result.missing });
                }
            } catch (e) {
                if (!disposed) {
                    void panel.webview.postMessage({ type: 'allTextures', order: [], details: {}, thumbnails: {}, missing: {}, error: e instanceof Error ? e.message : String(e) });
                }
            }
        };

        panel.webview.onDidReceiveMessage(async (message: { type: string; name?: string; on?: boolean; model?: string; material?: string }) => {
            try {
                if (message.type === 'ready') {
                    await load();
                } else if (message.type === 'allTextures') {
                    await loadAll();
                } else if (message.type === 'openTexture' && message.name) {
                    const file = texturePaths[message.name];
                    if (file) {
                        // The mod's copy as the project view opens it, or the dump's read-only; a BNTX at the texture inside it.
                        const fileUri = modTextures.has(message.name) ? toSarcUri(vscode.Uri.file(file)) : toDumpUri(vscode.Uri.file(file));
                        await vscode.commands.executeCommand('totk-editor.openBntxTexture', isTxtgFile(file) ? fileUri : vscode.Uri.joinPath(fileUri, message.name));
                    }
                } else if (message.type === 'addTextureToActiveProject' && message.name && !modTextures.has(message.name)) {
                    const file = texturePaths[message.name];
                    if (file) {
                        // The Game Dump's own command, so it goes where that would put it (the active option included).
                        const item = new DumpTreeItem(path.basename(file), toDumpUri(vscode.Uri.file(file)), vscode.TreeItemCollapsibleState.None, 'dumpFile');
                        await vscode.commands.executeCommand('totk-editor.addDumpToActiveProject', item);
                    }
                } else if (message.type === 'export') {
                    await this.exportModel(uri);
                } else if (message.type === 'editPatternsText') {
                    await openPatternsText(message.name === 'anim' ? animPath : undefined, uri);
                } else if (message.type === 'setMaterialVisible' && !readOnly && typeof message.on === 'boolean' && message.model && message.material) {
                    // Not reloaded, so the view stays where it is; the webview puts the box back if nothing was written.
                    let ok = false;
                    try {
                        await this.setMaterialVisible(uri, message.model, message.material, message.on);
                        ok = true;
                    } finally {
                        void panel.webview.postMessage({ type: 'materialVisible', model: message.model, material: message.material, visible: ok ? message.on : !message.on });
                    }
                } else if (message.type === 'setLoadAttachAnim' && !readOnly && typeof message.on === 'boolean') {
                    // Reloaded either way, which also puts the button back if nothing was written.
                    try {
                        await this.setLoadAttachAnim(uri, message.on);
                    } finally {
                        await load();
                    }
                }
            } catch (e) {
                void vscode.window.showErrorMessage(`Model viewer: ${e instanceof Error ? e.message : String(e)}`);
            }
        });
    }

    private requireHost(): string {
        const hostExe = this.getHost();
        if (!hostExe) {
            throw new Error(HOST_MISSING);
        }
        return hostExe;
    }

    /** Saves the BFRES without its compression. */
    private async exportModel(uri: vscode.Uri): Promise<void> {
        const hostExe = this.requireHost();
        const where = locate(uri);
        const result = await runBridgeJsonAsync<{ path: string; name: string }>(
            hostExe, ['export-model', where.archive, ...(where.inner ? [where.inner] : [])], undefined, this.getBridgeEnv());
        try {
            const target = await vscode.window.showSaveDialog({
                title: 'Export BFRES (decompressed)',
                defaultUri: vscode.Uri.file(path.join(path.dirname(where.archive), result.name)),
                filters: { BFRES: ['bfres'] },
            });
            if (!target) {
                return;
            }
            await fs.promises.copyFile(result.path, target.fsPath);
            void vscode.window.showInformationMessage(`Exported ${path.basename(target.fsPath)}.`);
        } finally {
            fs.promises.unlink(result.path).catch(() => undefined);
        }
    }

    /**
     * Adds or removes the empty `LoadAttachAnim.flag` the model embeds to make the game load its `Prefix.anim.bfres.zs`.
     * True when the file changed.
     */
    /** Sets a material's visibility flag in the file. */
    private async setMaterialVisible(uri: vscode.Uri, model: string, material: string, on: boolean): Promise<void> {
        const hostExe = this.requireHost();
        const where = locate(uri);
        await runBridgeJsonAsync<{ changed: boolean }>(
            hostExe, ['set-material-visible', where.archive, where.inner, model, material, on ? 'on' : 'off'], undefined, this.getBridgeEnv());
    }

    private async setLoadAttachAnim(uri: vscode.Uri, on: boolean): Promise<boolean> {
        const hostExe = this.requireHost();
        const where = locate(uri);
        const result = await runBridgeJsonAsync<{ changed: boolean }>(
            hostExe, ['set-load-attach-anim', where.archive, where.inner, on ? 'on' : 'off'], undefined, this.getBridgeEnv());
        if (result.changed) {
            void vscode.window.showInformationMessage(on ? 'Added LoadAttachAnim.flag: the game loads this model\'s animation file.' : 'Removed LoadAttachAnim.flag: the game no longer loads this model\'s animation file.');
        }
        return result.changed;
    }

}

function buildHtml(fileName: string, readOnly: boolean, textEditable: boolean): string {
    const title = escapeHtml(fileName);
    return /* html */ `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<style>
    * { box-sizing: border-box; margin: 0; padding: 0; }
    body {
        font-family: var(--vscode-font-family, 'Segoe UI', sans-serif);
        font-size: 13px;
        color: var(--vscode-foreground, #ccc);
        background: var(--vscode-editor-background, #1e1e1e);
        padding: 12px 20px 20px;
        min-height: 100vh;
    }
    .tabs { display: flex; gap: 2px; border-bottom: 1px solid var(--vscode-panel-border, #444); margin-bottom: 14px; }
    .tab {
        background: none; border: none; border-bottom: 2px solid transparent; margin-bottom: -1px;
        color: var(--vscode-descriptionForeground, #999); padding: 6px 12px; cursor: pointer; font: inherit;
    }
    .tab:hover { color: var(--vscode-foreground, #ccc); }
    .tab.active { color: var(--vscode-foreground, #fff); border-bottom-color: var(--vscode-focusBorder, #007acc); }
    .tab .count { font-size: 11px; opacity: .7; margin-left: 4px; }
    .main { display: flex; gap: 24px; align-items: flex-start; }
    .hidden-tab { display: none !important; }
    /* ---- texture grid ---- */
    .grid-bar { display: flex; gap: 10px; align-items: center; margin-bottom: 12px; flex-wrap: wrap; }
    .grid-bar input[type=search] {
        background: var(--vscode-input-background, #3c3c3c); color: var(--vscode-input-foreground, #ccc);
        border: 1px solid var(--vscode-input-border, transparent); padding: 4px 8px; border-radius: 2px; width: 220px; font: inherit;
    }
    .grid-bar input[type=search]:focus { outline: 1px solid var(--vscode-focusBorder, #007acc); }
    .grid-bar select {
        background: var(--vscode-dropdown-background, #3c3c3c); color: var(--vscode-dropdown-foreground, #ccc);
        border: 1px solid var(--vscode-dropdown-border, #3c3c3c); padding: 3px 4px; font: inherit;
    }
    .grid-bar label { display: flex; align-items: center; gap: 6px; }
    .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(var(--tile, 168px), 1fr)); gap: 12px; }
    .group-title { grid-column: 1 / -1; font-weight: 600; margin-top: 6px; padding-bottom: 2px; border-bottom: 1px solid var(--vscode-panel-border, #333); }
    .group-title:first-child { margin-top: 0; }
    .tile {
        border: 1px solid var(--vscode-panel-border, #444); border-radius: 4px; overflow: hidden;
        background: var(--vscode-sideBarSectionHeader-background, #252526); display: flex; flex-direction: column;
    }
    .tile.openable { cursor: pointer; }
    .tile.openable:hover { border-color: var(--vscode-focusBorder, #007acc); }
    .thumb {
        aspect-ratio: 1; display: flex; align-items: center; justify-content: center;
        background: repeating-conic-gradient(#333 0% 25%, #222 0% 50%) 0 0 / 16px 16px;
    }
    .thumb img { max-width: 100%; max-height: 100%; image-rendering: pixelated; }
    .thumb.big img { image-rendering: auto; }
    .thumb .none { color: #e8a040; padding: 10px; text-align: center; font-size: 12px; word-break: break-word; }
    .tile-info { padding: 6px 8px; display: flex; flex-direction: column; gap: 2px; min-width: 0; }
    .tile-name { font-weight: 600; word-break: break-all; }
    .tile-meta { font-size: 11px; color: var(--vscode-descriptionForeground, #999); }
    .grid-note { color: var(--vscode-descriptionForeground, #999); padding: 20px 0; }
    .menu {
        position: fixed; z-index: 10; min-width: 190px; padding: 4px 0;
        background: var(--vscode-menu-background, #252526); color: var(--vscode-menu-foreground, #ccc);
        border: 1px solid var(--vscode-menu-border, #454545); border-radius: 4px; box-shadow: 0 2px 8px rgba(0,0,0,.4);
    }
    .menu-item { padding: 4px 14px; cursor: pointer; white-space: nowrap; }
    .menu-item:hover { background: var(--vscode-menu-selectionBackground, #04395e); color: var(--vscode-menu-selectionForeground, #fff); }
    .menu-item.disabled { opacity: .5; cursor: default; }
    .menu-item.disabled:hover { background: none; color: inherit; }
    .view-panel { flex: 0 0 auto; display: flex; flex-direction: column; }
    .toolbar { display: flex; align-items: center; gap: 8px; padding: 0 0 6px 0; flex-wrap: wrap; }
    .tool {
        height: 28px; min-width: 28px; padding: 0 8px;
        display: flex; align-items: center; justify-content: center;
        background: var(--vscode-toolbar-hoverBackground, rgba(90,93,94,.31));
        color: var(--vscode-foreground, #ccc);
        border: 1px solid transparent; border-radius: 4px; cursor: pointer; font-size: 12px;
    }
    .tool:hover { background: var(--vscode-toolbar-activeBackground, rgba(99,102,103,.31)); border-color: var(--vscode-panel-border, #444); }
    .tool.on { border-color: var(--vscode-focusBorder, #007acc); }
    .hint { font-size: 11px; color: var(--vscode-descriptionForeground, #999); user-select: none; }
    /* The picture's width, which its toolbar wraps to. */
    :root { --stage: clamp(256px, calc(100vw - 460px), 512px); }
    .toolbar { max-width: var(--stage); }
    /* A fixed square, like the texture viewer's picture, shrinking only when the editor is narrow. */
    .stage { position: relative; width: var(--stage); aspect-ratio: 1; border: 1px solid var(--vscode-panel-border, #444); }
    .stage.bg-checker { background: repeating-conic-gradient(#333 0% 25%, #222 0% 50%) 0 0 / 16px 16px; }
    .stage.bg-dark { background: #111; }
    .stage.bg-light { background: #ddd; }
    canvas { position: absolute; inset: 0; width: 100%; height: 100%; display: block; cursor: grab; }
    canvas:active { cursor: grabbing; }
    .overlay { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; color: #888; pointer-events: none; text-align: center; padding: 16px; }
    .overlay.error { color: #e8a040; }
    .props-panel { flex: 1 1 auto; min-width: 280px; max-width: 400px; max-height: calc(100vh - 90px); overflow-y: auto; }
    .buttons { margin-bottom: 12px; display: flex; gap: 8px; justify-content: flex-end; flex-wrap: wrap; }
    .save-btn {
        background: var(--vscode-button-background, #0e639c); color: var(--vscode-button-foreground, #fff);
        border: none; padding: 6px 12px; cursor: pointer; border-radius: 2px; font-weight: 500;
    }
    .save-btn:hover { background: var(--vscode-button-hoverBackground, #1177bb); }
    .save-btn:disabled { opacity: .5; cursor: default; }
    .prop-section { margin-bottom: 16px; }
    .prop-section-header {
        font-size: 13px; font-weight: 600; color: var(--vscode-foreground, #ddd);
        background: var(--vscode-sideBarSectionHeader-background, #252526);
        padding: 5px 8px; border: 1px solid var(--vscode-panel-border, #444); border-bottom: none;
        cursor: pointer; user-select: none;
    }
    .prop-section-header::before { content: '\\25BE  '; font-size: 10px; }
    .prop-section.collapsed .prop-section-header::before { content: '\\25B8  '; }
    .prop-section.collapsed table { display: none; }
    table { width: 100%; border-collapse: collapse; border: 1px solid var(--vscode-panel-border, #333); table-layout: fixed; }
    td { padding: 3px 8px; border-bottom: 1px solid var(--vscode-panel-border, #2a2a2a); vertical-align: top; overflow: hidden; text-overflow: ellipsis; }
    td:first-child { color: var(--vscode-descriptionForeground, #999); white-space: nowrap; width: 120px; }
    td:last-child { color: var(--vscode-foreground, #ddd); font-weight: 500; word-break: break-all; }
    tr.shape-row { cursor: pointer; }
    tr.shape-row td:first-child { width: auto; color: var(--vscode-foreground, #ddd); white-space: normal; word-break: break-all; }
    tr.shape-row td:last-child { width: 90px; font-weight: 400; color: var(--vscode-descriptionForeground, #999); text-align: right; word-break: normal; }
    tr.shape-row.selected td { background: var(--vscode-list-activeSelectionBackground, #094771); color: var(--vscode-list-activeSelectionForeground, #fff); }
    tr.shape-row.hidden td:first-child, tr.material-row.hidden td:first-child { opacity: .5; text-decoration: line-through; }
    .swatch { display: inline-block; width: 10px; height: 10px; border-radius: 2px; margin-right: 6px; vertical-align: middle; }
    .muted { color: var(--vscode-descriptionForeground, #999); font-weight: 400; }
    .warn { color: #e8a040; font-weight: 400; }
    input[type=checkbox] { vertical-align: middle; margin-right: 6px; }
    .pattern-select {
        width: 100%; background: var(--vscode-dropdown-background, #3c3c3c); color: var(--vscode-dropdown-foreground, #ccc);
        border: 1px solid var(--vscode-dropdown-border, #3c3c3c); padding: 2px 4px; font: inherit;
    }
    .pattern-frame { display: flex; align-items: center; gap: 6px; }
    .pattern-frame .tool { height: 22px; min-width: 26px; padding: 0 4px; font-size: 10px; }
    .pattern-frame input[type=range] { flex: 1; min-width: 60px; }
    .pattern-frame span { font-weight: 400; white-space: nowrap; font-variant-numeric: tabular-nums; }
    /* Too narrow for the picture and the panel side by side: the panel goes under the picture. */
    @media (max-width: 760px) {
        body { padding: 10px 12px 16px; }
        .main { flex-direction: column; align-items: stretch; gap: 16px; }
        .view-panel { align-items: center; }
        .toolbar { max-width: none; justify-content: center; }
        :root { --stage: min(512px, calc(100vw - 24px)); }
        .props-panel { min-width: 0; max-width: none; max-height: none; overflow: visible; }
        .buttons { justify-content: flex-start; }
    }
</style>
</head>
<body>
    <div class="tabs">
        <button class="tab active" data-tab="model">Model</button>
        <button class="tab" data-tab="textures">Textures<span class="count" id="texCount"></span></button>
    </div>
    <div class="hidden-tab" id="texturesTab">
        <div class="grid-bar">
            <input type="search" id="texFilter" placeholder="Filter by texture, material or sampler">
            <label>Group by <select id="texGroup">
                <option value="none">nothing</option>
                <option value="material" selected>material</option>
                <option value="sampler">sampler</option>
            </select></label>
            <label>Size <select id="texSize">
                <option value="120">small</option>
                <option value="168" selected>medium</option>
                <option value="256">large</option>
            </select></label>
            <span class="hint">Click a texture from the romfs to open it in the texture viewer</span>
        </div>
        <div class="grid" id="grid"><div class="grid-note">Loading textures...</div></div>
    </div>
    <div class="main" id="modelTab">
    <div class="view-panel">
        <div class="toolbar">
            <button class="tool" id="resetBtn" title="Frame the model">Reset View</button>
            <button class="tool on" id="texBtn" title="Draw textures">Textures</button>
            <button class="tool" id="wireBtn" title="Draw wireframe">Wireframe</button>
            <button class="tool" id="normalBtn" title="Colour by normals">Normals</button>
            <button class="tool" id="bgBtn" title="Toggle background" style="font-weight:bold;">B</button>
            <span class="hint">Drag to orbit, right-drag or Shift-drag to pan, scroll to zoom</span>
        </div>
        <div class="stage bg-checker" id="stage">
            <canvas id="canvas"></canvas>
            <div class="overlay" id="overlay">Loading ${title}...</div>
        </div>
    </div>
    <div class="props-panel">
        <div class="buttons">
            <button class="save-btn" id="exportBtn" disabled>Export BFRES</button>
        </div>
        <div id="props"></div>
    </div>
    </div>
<script>
(function () {
    const vscode = acquireVsCodeApi();
    const READ_ONLY = ${readOnly ? 'true' : 'false'};
    // Whether this file's own texture pattern animations open as text (a plain .bfres; a MeshCodec package doesn't).
    const TEXT_EDITABLE = ${textEditable ? 'true' : 'false'};
    const canvas = document.getElementById('canvas');
    const overlay = document.getElementById('overlay');
    const props = document.getElementById('props');
    const gl = canvas.getContext('webgl2', { antialias: true, premultipliedAlpha: false });

    const PALETTE = [[0.86,0.55,0.38],[0.45,0.68,0.86],[0.58,0.80,0.47],[0.85,0.72,0.40],[0.72,0.55,0.85],[0.45,0.80,0.75],[0.88,0.50,0.60],[0.70,0.70,0.70]];

    let shapes = [];          // { info, vao, count, lineVao, lineCount, color, texName, visible }
    let textures = {};        // name -> WebGLTexture
    let selected = -1;
    let useTextures = true, wireframe = false, showNormals = false, bgState = 0;
    let center = [0, 0, 0], radius = 1;
    let yaw = 0.6, pitch = 0.35, distance = 3, target = [0, 0, 0];

    function setOverlay(text, isError) {
        overlay.textContent = text || '';
        overlay.style.display = text ? 'flex' : 'none';
        overlay.classList.toggle('error', !!isError);
    }

    if (!gl) {
        setOverlay('WebGL 2 is not available, so the model cannot be drawn.', true);
    }

    // ---- GL setup ----

    const VS = \`#version 300 es
    layout(location=0) in vec3 aPos;
    layout(location=1) in vec3 aNormal;
    layout(location=2) in vec2 aUv;
    uniform mat4 uViewProj;
    out vec3 vNormal;
    out vec2 vUv;
    void main() { vNormal = aNormal; vUv = aUv; gl_Position = uViewProj * vec4(aPos, 1.0); }\`;

    const FS = \`#version 300 es
    precision highp float;
    in vec3 vNormal;
    in vec2 vUv;
    uniform sampler2D uTex;
    uniform int uMode;        // 0 colour, 1 texture, 2 normals, 3 flat line colour
    uniform vec3 uColor;
    uniform vec3 uLightDir;
    uniform float uHighlight;
    uniform float uHasNormal;
    out vec4 outColor;
    void main() {
        if (uMode == 3) { outColor = vec4(uColor, 1.0); return; }
        vec3 n = normalize(vNormal);
        if (uMode == 2) { outColor = vec4(n * 0.5 + 0.5, 1.0); return; }
        vec4 base = vec4(uColor, 1.0);
        if (uMode == 1) {
            base = texture(uTex, vUv);
            if (base.a < 0.4) discard;
        }
        float light = 1.0;
        if (uHasNormal > 0.5) {
            float d = abs(dot(n, normalize(uLightDir)));
            float sky = 0.5 + 0.5 * n.y;
            light = 0.35 + 0.15 * sky + 0.6 * d;
        }
        vec3 rgb = base.rgb * light;
        rgb = mix(rgb, vec3(1.0, 0.75, 0.2), uHighlight * 0.35);
        outColor = vec4(rgb, 1.0);
    }\`;

    function compile(type, source) {
        const s = gl.createShader(type);
        gl.shaderSource(s, source);
        gl.compileShader(s);
        if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s));
        return s;
    }

    let program, loc = {};
    if (gl) {
        program = gl.createProgram();
        gl.attachShader(program, compile(gl.VERTEX_SHADER, VS));
        gl.attachShader(program, compile(gl.FRAGMENT_SHADER, FS));
        gl.linkProgram(program);
        if (!gl.getProgramParameter(program, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(program));
        for (const name of ['uViewProj', 'uTex', 'uMode', 'uColor', 'uLightDir', 'uHighlight', 'uHasNormal']) loc[name] = gl.getUniformLocation(program, name);
    }

    // ---- matrices (column-major, as GL wants them) ----

    function perspective(fovy, aspect, near, far) {
        const f = 1 / Math.tan(fovy / 2), nf = 1 / (near - far);
        return [f / aspect,0,0,0, 0,f,0,0, 0,0,(far + near) * nf,-1, 0,0,2 * far * near * nf,0];
    }
    function lookAt(eye, at, up) {
        let zx = eye[0] - at[0], zy = eye[1] - at[1], zz = eye[2] - at[2];
        let l = Math.hypot(zx, zy, zz) || 1; zx /= l; zy /= l; zz /= l;
        let xx = up[1] * zz - up[2] * zy, xy = up[2] * zx - up[0] * zz, xz = up[0] * zy - up[1] * zx;
        l = Math.hypot(xx, xy, xz) || 1; xx /= l; xy /= l; xz /= l;
        const yx = zy * xz - zz * xy, yy = zz * xx - zx * xz, yz = zx * xy - zy * xx;
        return [xx,yx,zx,0, xy,yy,zy,0, xz,yz,zz,0,
            -(xx * eye[0] + xy * eye[1] + xz * eye[2]), -(yx * eye[0] + yy * eye[1] + yz * eye[2]), -(zx * eye[0] + zy * eye[1] + zz * eye[2]), 1];
    }
    function multiply(a, b) {
        const out = new Array(16);
        for (let c = 0; c < 4; c++) for (let r = 0; r < 4; r++) {
            let s = 0;
            for (let k = 0; k < 4; k++) s += a[k * 4 + r] * b[c * 4 + k];
            out[c * 4 + r] = s;
        }
        return out;
    }
    function eyePosition() {
        return [target[0] + distance * Math.cos(pitch) * Math.sin(yaw), target[1] + distance * Math.sin(pitch), target[2] + distance * Math.cos(pitch) * Math.cos(yaw)];
    }

    // ---- drawing ----

    let pending = false;
    function requestDraw() {
        if (pending || !gl) return;
        pending = true;
        requestAnimationFrame(() => { pending = false; draw(); });
    }

    function draw() {
        const dpr = window.devicePixelRatio || 1;
        const w = Math.max(1, Math.floor(canvas.clientWidth * dpr)), h = Math.max(1, Math.floor(canvas.clientHeight * dpr));
        if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
        gl.viewport(0, 0, w, h);
        gl.clearColor(0, 0, 0, 0);
        gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
        if (shapes.length === 0) return;

        gl.enable(gl.DEPTH_TEST);
        gl.disable(gl.CULL_FACE);
        gl.useProgram(program);
        const eye = eyePosition();
        const near = Math.max(radius * 0.001, distance * 0.01), far = distance + radius * 10;
        gl.uniformMatrix4fv(loc.uViewProj, false, multiply(perspective(0.8, w / h, near, far), lookAt(eye, target, [0, 1, 0])));
        gl.uniform3f(loc.uLightDir, eye[0] - target[0] + radius, eye[1] - target[1] + radius, eye[2] - target[2]);
        gl.uniform1i(loc.uTex, 0);

        gl.enable(gl.POLYGON_OFFSET_FILL);
        gl.polygonOffset(1, 1);
        shapes.forEach((shape, i) => {
            if (!shape.visible || !shape.vao || (shape.material && shape.material.visible === false)) return;
            const texName = shapeTexture(shape);
            const tex = useTextures && texName ? textures[texName] : undefined;
            gl.uniform1i(loc.uMode, showNormals && shape.hasNormal ? 2 : tex ? 1 : 0);
            gl.uniform3fv(loc.uColor, shape.color);
            gl.uniform1f(loc.uHighlight, i === selected ? 1 : 0);
            gl.uniform1f(loc.uHasNormal, shape.hasNormal ? 1 : 0);
            gl.activeTexture(gl.TEXTURE0);
            gl.bindTexture(gl.TEXTURE_2D, tex || null);
            gl.bindVertexArray(shape.vao);
            gl.drawElements(gl.TRIANGLES, shape.count, gl.UNSIGNED_INT, 0);
        });
        gl.disable(gl.POLYGON_OFFSET_FILL);

        if (wireframe) {
            gl.uniform1i(loc.uMode, 3);
            shapes.forEach((shape, i) => {
                if (!shape.visible || !shape.vao || (shape.material && shape.material.visible === false)) return;
                if (!shape.lineVao) buildLines(shape);
                gl.uniform3fv(loc.uColor, i === selected ? [1, 0.8, 0.2] : [0.1, 0.1, 0.1]);
                gl.bindVertexArray(shape.lineVao);
                gl.drawElements(gl.LINES, shape.lineCount, gl.UNSIGNED_INT, 0);
            });
        }
        gl.bindVertexArray(null);
    }

    function buildLines(shape) {
        const tri = shape.indices;
        const lines = new Uint32Array(tri.length * 2);
        for (let i = 0; i + 2 < tri.length; i += 3) {
            lines.set([tri[i], tri[i + 1], tri[i + 1], tri[i + 2], tri[i + 2], tri[i]], i * 2);
        }
        shape.lineVao = gl.createVertexArray();
        gl.bindVertexArray(shape.lineVao);
        gl.bindBuffer(gl.ARRAY_BUFFER, shape.positionBuffer);
        gl.enableVertexAttribArray(0);
        gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 0, 0);
        gl.vertexAttrib3f(1, 0, 1, 0);
        gl.vertexAttrib2f(2, 0, 0);
        const ebo = gl.createBuffer();
        gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, ebo);
        gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, lines, gl.STATIC_DRAW);
        shape.lineCount = lines.length;
        gl.bindVertexArray(null);
    }

    // Bytes from the extension, in whatever form the message carried them.
    function toBytes(value) {
        if (value instanceof ArrayBuffer) return new Uint8Array(value);
        if (ArrayBuffer.isView(value)) return new Uint8Array(value.buffer, value.byteOffset, value.byteLength);
        if (value && Array.isArray(value.data)) return Uint8Array.from(value.data);
        if (value && typeof value === 'object') return Uint8Array.from(Object.values(value));
        throw new Error('The geometry did not arrive as bytes.');
    }

    function upload(info, data) {
        const bytes = toBytes(data);
        const buffer = bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength);
        const floats = (part, size) => new Float32Array(buffer, part[0], part[1] * size);
        let index = 0;
        shapes = [];
        for (const model of info.models) {
            for (const s of model.shapes) {
                const shape = { info: s, model, visible: true, color: PALETTE[index++ % PALETTE.length], hasNormal: false };
                const material = model.materials[s.materialIndex];
                shape.texName = material && material.albedo;
                shape.material = material;
                const g = s.geometry;
                if (g && gl) {
                    shape.vao = gl.createVertexArray();
                    gl.bindVertexArray(shape.vao);
                    shape.positionBuffer = gl.createBuffer();
                    gl.bindBuffer(gl.ARRAY_BUFFER, shape.positionBuffer);
                    gl.bufferData(gl.ARRAY_BUFFER, floats(g.position, 3), gl.STATIC_DRAW);
                    gl.enableVertexAttribArray(0);
                    gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 0, 0);
                    if (g.normal) {
                        gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
                        gl.bufferData(gl.ARRAY_BUFFER, floats(g.normal, 3), gl.STATIC_DRAW);
                        gl.enableVertexAttribArray(1);
                        gl.vertexAttribPointer(1, 3, gl.FLOAT, false, 0, 0);
                        shape.hasNormal = true;
                    } else {
                        gl.vertexAttrib3f(1, 0, 1, 0);
                    }
                    if (g.uv) {
                        gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
                        gl.bufferData(gl.ARRAY_BUFFER, floats(g.uv, 2), gl.STATIC_DRAW);
                        gl.enableVertexAttribArray(2);
                        gl.vertexAttribPointer(2, 2, gl.FLOAT, false, 0, 0);
                    } else {
                        gl.vertexAttrib2f(2, 0, 0);
                    }
                    shape.indices = new Uint32Array(buffer, g.index[0], g.index[1]);
                    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, gl.createBuffer());
                    gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, shape.indices, gl.STATIC_DRAW);
                    shape.count = g.index[1];
                    gl.bindVertexArray(null);
                }
                shapes.push(shape);
            }
        }
    }

    function frame(bounds) {
        if (bounds) {
            const min = bounds.min, max = bounds.max;
            center = [(min[0] + max[0]) / 2, (min[1] + max[1]) / 2, (min[2] + max[2]) / 2];
            radius = Math.max(1e-4, Math.hypot(max[0] - min[0], max[1] - min[1], max[2] - min[2]) / 2);
        }
        target = center.slice();
        yaw = 0.6; pitch = 0.35;
        distance = radius / Math.sin(0.4) * 1.1;
        requestDraw();
    }

    function loadTexture(name, bytes) {
        return new Promise(resolve => {
            const img = new Image();
            let url;
            try { url = URL.createObjectURL(new Blob([toBytes(bytes)], { type: 'image/png' })); } catch { resolve(); return; }
            img.onload = () => {
                const tex = gl.createTexture();
                gl.bindTexture(gl.TEXTURE_2D, tex);
                gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, img);
                gl.generateMipmap(gl.TEXTURE_2D);
                gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
                gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
                gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.REPEAT);
                gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.REPEAT);
                textures[name] = tex;
                URL.revokeObjectURL(url);
                resolve();
            };
            img.onerror = () => { URL.revokeObjectURL(url); resolve(); };
            img.src = url;
        });
    }

    // ---- texture pattern animations: a material's sampler switched between textures by frame ----

    let patterns = [];             // read-model's texturePatterns
    let patternIndex = -1;         // the one applied, or -1 for the materials' own textures
    let patternFrame = 0;
    let playing = false, playStart = 0, playFrom = 0;

    function patternEnd(p) {
        let end = p.frameCount;
        for (const t of p.tracks) for (const k of t.keys) end = Math.max(end, k[0]);
        return end;
    }

    // A step track's texture at a frame: the last key at or before it (the first key before any).
    function patternTexture(p, track, frame) {
        let index = track.keys[0][1];
        for (const k of track.keys) { if (k[0] <= frame) index = k[1]; else break; }
        return p.textures[index];
    }

    // The texture a shape is drawn with: the applied pattern's, when it changes the material's colour sampler.
    function shapeTexture(shape) {
        const p = patterns[patternIndex];
        const material = shape.material;
        if (p && material && material.albedoSampler) {
            const track = p.tracks.find(t => t.material === material.name && t.sampler === material.albedoSampler);
            if (track) return patternTexture(p, track, Math.floor(patternFrame));
        }
        return shape.texName;
    }

    function patternSection() {
        if (!patterns.length) return '';
        const options = '<option value="-1">None</option>'
            + patterns.map((p, i) => '<option value="' + i + '"' + (i === patternIndex ? ' selected' : '') + '>' + esc(p.name) + '</option>').join('');
        const p = patterns[patternIndex];
        let rows = row('Animation', '<select id="patternSelect" class="pattern-select">' + options + '</select>');
        if (p) {
            const end = patternEnd(p);
            rows += row('Frame', '<div class="pattern-frame">'
                + '<button class="tool" id="patternPlay" title="Play"' + (end > 0 ? '' : ' disabled') + '>' + (playing ? '\\u275a\\u275a' : '\\u25b6') + '</button>'
                + '<input type="range" id="patternSlider" min="0" max="' + end + '" step="1" value="' + Math.floor(patternFrame) + '"' + (end > 0 ? '' : ' disabled') + '>'
                + '<span id="patternFrameText">' + Math.floor(patternFrame) + ' / ' + end + '</span></div>');
            const which = p.source === currentInfo.animFile ? 'anim' : TEXT_EDITABLE ? 'self' : '';
            rows += row('Source', esc(p.source) + ' <span class="muted">' + p.textures.length + ' texture' + (p.textures.length === 1 ? '' : 's') + (p.loop ? ', loops' : '') + '</span>'
                + (which ? '<br>' + editTextButton(which) : ''));
            rows += '<tbody id="patternTracks">' + patternTrackRows(p) + '</tbody>';
        }
        return section('Texture patterns (' + patterns.length + ')', rows);
    }

    function patternTrackRows(p) {
        const frame = Math.floor(patternFrame);
        const colour = new Set(shapes.filter(s => s.material && s.material.albedoSampler).map(s => s.material.name + '\\u0000' + s.material.albedoSampler));
        return p.tracks.map(t => row(t.material, '<span class="muted">' + esc(t.sampler) + '</span> ' + esc(patternTexture(p, t, frame))
            + (colour.has(t.material + '\\u0000' + t.sampler) ? '' : ' <span class="muted" title="Only the colour texture is drawn">(not drawn)</span>'))).join('');
    }

    function setPatternFrame(frame) {
        patternFrame = frame;
        const p = patterns[patternIndex];
        if (!p) return;
        const slider = document.getElementById('patternSlider');
        if (slider && Number(slider.value) !== Math.floor(frame)) slider.value = String(Math.floor(frame));
        const text = document.getElementById('patternFrameText');
        if (text) text.textContent = Math.floor(frame) + ' / ' + patternEnd(p);
        const tracks = document.getElementById('patternTracks');
        if (tracks) tracks.innerHTML = patternTrackRows(p);
        requestDraw();
    }

    function setPlaying(on) {
        playing = on;
        const btn = document.getElementById('patternPlay');
        if (btn) { btn.textContent = on ? '\\u275a\\u275a' : '\\u25b6'; btn.title = on ? 'Pause' : 'Play'; }
        if (on) { playStart = performance.now(); playFrom = patternFrame; requestAnimationFrame(tick); }
    }

    // The game runs these at 30 frames a second.
    function tick(now) {
        const p = patterns[patternIndex];
        if (!playing || !p) { playing = false; return; }
        const end = patternEnd(p);
        let frame = playFrom + (now - playStart) * 30 / 1000;
        if (frame > end) {
            if (p.loop && end > 0) frame = frame % (end + 1);
            else { setPatternFrame(end); setPlaying(false); return; }
        }
        if (Math.floor(frame) !== Math.floor(patternFrame)) setPatternFrame(frame); else patternFrame = frame;
        requestAnimationFrame(tick);
    }

    // ---- the panel on the right ----

    function esc(v) {
        return String(v ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
    }
    function row(label, value) { return '<tr><td>' + esc(label) + '</td><td>' + value + '</td></tr>'; }
    function section(title, rows, collapsed) {
        return '<div class="prop-section' + (collapsed ? ' collapsed' : '') + '"><div class="prop-section-header">' + esc(title) + '</div><table>' + rows + '</table></div>';
    }
    function bytes(n) {
        if (n < 1024) return n + ' B';
        if (n < 1048576) return (n / 1024).toFixed(1) + ' KB';
        return (n / 1048576).toFixed(2) + ' MB';
    }
    function list(names) {
        return names.length ? names.map(esc).join('<br>') : '<span class="muted">none</span>';
    }
    function rgb(c) { return 'rgb(' + c.map(x => Math.round(x * 255)).join(',') + ')'; }

    // Opens the texture pattern animations of this file ('self') or of its companion animation file ('anim') as YAML.
    function editTextButton(which) {
        return '<button class="tool" data-edit-patterns="' + which + '" title="Open the texture pattern animations as YAML in the text editor">Edit texture patterns as text</button>';
    }

    // LoadAttachAnim.flag, an empty embedded file, makes the game load the model's Prefix.anim.bfres.zs with it.
    function loadAttachAnimRow(info) {
        const on = !!info.loadAttachAnim;
        let html = on ? 'loaded' : '<span class="muted">not loaded</span>';
        if (info.animFile) html += ' <span class="muted">(' + esc(info.animFile) + ')</span>';
        if (info.animPath) html += '<br>' + editTextButton('anim');
        if (on && !info.animFile) html += '<br><span class="warn">LoadAttachAnim.flag is set, but no animation file was found next to the model or in romfs/Model.</span>';
        if (!on && info.animFile) html += '<br><span class="warn">The animation file exists, but the game won\\'t load it without LoadAttachAnim.flag.</span>';
        if (!READ_ONLY) html += '<br>' + loadAttachAnimButton(on);
        return html;
    }

    function loadAttachAnimButton(on) {
        return '<button class="tool" data-load-attach-anim="' + (on ? '0' : '1') + '" title="'
            + (on ? 'Remove the embedded LoadAttachAnim.flag' : 'Embed an empty LoadAttachAnim.flag so the game loads the animation file')
            + '">' + (on ? 'Remove LoadAttachAnim.flag' : 'Add LoadAttachAnim.flag') + '</button>';
    }

    let missingTextures = {}, textureNote = '';

    function renderProps(info) {
        let vertices = 0, triangles = 0, bones = 0, materials = 0;
        for (const m of info.models) {
            bones += m.bones.length; materials += m.materials.length;
            for (const s of m.shapes) { vertices += s.vertexCount || 0; triangles += s.triangleCount || 0; }
        }
        let html = section('File', [
            row('Name', esc(info.name)),
            row('Platform', esc(info.platform) + ' <span class="muted">v' + esc(info.version) + '</span>'),
            row('Compression', esc(info.compression)),
            row('Size', bytes(info.storedSize) + (info.storedSize !== info.bfresSize ? ' <span class="muted">(' + bytes(info.bfresSize) + ' unpacked)</span>' : '')),
            row('Models', String(info.models.length)),
            row('Shapes', String(shapes.length)),
            row('Materials', String(materials)),
            row('Bones', String(bones)),
            row('Vertices', vertices.toLocaleString()),
            row('Triangles', triangles.toLocaleString()),
            row('Animation file', loadAttachAnimRow(info)),
            ...(TEXT_EDITABLE && (info.patternAnimations > 0 || info.models.length === 0)
                ? [row('Texture patterns', info.patternAnimations + ' animation' + (info.patternAnimations === 1 ? '' : 's') + '<br>' + editTextButton('self'))] : []),
        ].join(''));

        let shapeRows = '';
        shapes.forEach((shape, i) => {
            const s = shape.info;
            const detail = s.unsupported ? '<span class="warn" title="' + esc(s.unsupported) + '">not drawn</span>' : (s.triangleCount || 0).toLocaleString() + ' tris';
            shapeRows += '<tr class="shape-row' + (i === selected ? ' selected' : '') + (shape.visible ? '' : ' hidden') + '" data-index="' + i + '"><td>'
                + '<input type="checkbox" data-toggle="' + i + '"' + (shape.visible ? ' checked' : '') + '>'
                + '<span class="swatch" style="background:' + rgb(shape.color) + '"></span>' + esc(s.name) + '</td><td>' + detail + '</td></tr>';
        });
        if (shapes.length) html += section('Shapes', shapeRows);
        html += patternSection();

        if (selected >= 0 && shapes[selected]) {
            const s = shapes[selected].info;
            html += section('Shape: ' + s.name, [
                row('Material', esc(s.material)),
                row('Bone', esc(s.bone)),
                row('Skinning', s.skinCount === 0 ? 'none (follows its bone)' : s.skinCount + ' weight' + (s.skinCount === 1 ? '' : 's') + ' per vertex'),
                row('Vertices', (s.vertexCount || 0).toLocaleString()),
                row('Triangles', (s.triangleCount || 0).toLocaleString()),
                row('LODs', String(s.lodCount)),
                ...(s.keyShapes ? [row('Key shapes', String(s.keyShapes))] : []),
                row('Attributes', list(s.attributes || [])),
                ...(s.unsupported ? [row('Not drawn', '<span class="warn">' + esc(s.unsupported) + '</span>')] : []),
            ].join(''));
        }

        info.models.forEach((m, modelIndex) => {
            let rows = '';
            for (const mat of m.materials) {
                const textureList = mat.textures.map(t => {
                    const isAlbedo = t.name === mat.albedo;
                    const flag = isAlbedo && missingTextures[t.name] ? ' <span class="warn" title="' + esc(missingTextures[t.name]) + '">(not found)</span>' : '';
                    return '<span class="muted">' + esc(t.sampler) + '</span> ' + (isAlbedo ? '<b>' + esc(t.name) + '</b>' : esc(t.name)) + flag;
                });
                const toggle = '<input type="checkbox" data-material-model="' + modelIndex + '" data-material="' + esc(mat.name) + '"' + (mat.visible ? ' checked' : '')
                    + (READ_ONLY ? ' disabled' : '') + ' title="Visibility flag: the game does not draw a hidden material">';
                rows += '<tr class="material-row' + (mat.visible ? '' : ' hidden') + '"><td title="' + esc(mat.name) + '">' + toggle + esc(mat.name) + '</td><td>'
                    + esc(mat.shadingModel || mat.shaderArchive || '') + (textureList.length ? '<br>' + textureList.join('<br>') : '') + '</td></tr>';
            }
            html += section('Materials' + (info.models.length > 1 ? ': ' + m.name : ''), rows || row('', '<span class="muted">none</span>'), true);
            html += section('Skeleton' + (info.models.length > 1 ? ': ' + m.name : ''), row('Bones', m.bones.length + (m.bones.length ? '<br><span class="muted">' + m.bones.slice(0, 200).map(esc).join(', ') + (m.bones.length > 200 ? ', ...' : '') + '</span>' : '')), true);
        });

        const a = info.animations || {};
        const animRows = [
            ['Skeletal', a.skeletal], ['Material', a.material], ['Visibility', a.visibility], ['Shape', a.shape],
        ].filter(([, names]) => names && names.length).map(([label, names]) => row(label + ' (' + names.length + ')', list(names))).join('');
        if (animRows) html += section('Animations', animRows, info.models.length > 0);
        // Shown even when empty in a file that can be changed, for the button that embeds the flag.
        const externalFiles = info.externalFiles || [];
        if (externalFiles.length || !READ_ONLY) {
            html += section('Embedded files', row('Files', list(externalFiles) + (READ_ONLY ? '' : '<br>' + loadAttachAnimButton(!!info.loadAttachAnim))), true);
        }
        if (textureNote) html += '<p class="warn" style="margin-top:8px">' + esc(textureNote) + '</p>';

        props.innerHTML = html;
    }

    props.addEventListener('change', event => {
        if (event.target.id !== 'patternSelect') return;
        setPlaying(false);
        patternIndex = Number(event.target.value);
        patternFrame = 0;
        renderProps(currentInfo);
        requestDraw();
    });
    props.addEventListener('input', event => {
        if (event.target.id !== 'patternSlider') return;
        setPlaying(false);
        setPatternFrame(Number(event.target.value));
    });

    props.addEventListener('click', event => {
        const el = event.target;
        if (el.dataset && el.dataset.editPatterns) {
            vscode.postMessage({ type: 'editPatternsText', name: el.dataset.editPatterns });
            return;
        }
        if (el.dataset && el.dataset.loadAttachAnim) {
            el.disabled = true;
            vscode.postMessage({ type: 'setLoadAttachAnim', on: el.dataset.loadAttachAnim === '1' });
            return;
        }
        if (el.id === 'patternPlay') {
            const p = patterns[patternIndex];
            if (p && !playing && Math.floor(patternFrame) >= patternEnd(p) && !p.loop) patternFrame = 0;
            setPlaying(!playing);
            return;
        }
        if (el.closest('.pattern-frame') || el.id === 'patternSelect') return;
        const header = el.closest('.prop-section-header');
        if (header) { header.parentElement.classList.toggle('collapsed'); return; }
        if (el.dataset && el.dataset.materialModel !== undefined) {
            const model = currentInfo.models[Number(el.dataset.materialModel)];
            const mat = model && model.materials.find(x => x.name === el.dataset.material);
            if (!mat || READ_ONLY) return;
            setMaterialVisible(model.name, mat.name, el.checked);
            el.disabled = true;
            vscode.postMessage({ type: 'setMaterialVisible', model: model.name, material: mat.name, on: el.checked });
            return;
        }
        if (el.dataset && el.dataset.toggle !== undefined) {
            const shape = shapes[Number(el.dataset.toggle)];
            shape.visible = el.checked;
            el.closest('tr').classList.toggle('hidden', !shape.visible);
            requestDraw();
            return;
        }
        const rowEl = el.closest('tr.shape-row');
        if (rowEl) {
            const index = Number(rowEl.dataset.index);
            selected = selected === index ? -1 : index;
            renderProps(currentInfo);
            requestDraw();
        }
    });

    // ---- input ----

    let drag = null;
    canvas.addEventListener('contextmenu', e => e.preventDefault());
    canvas.addEventListener('pointerdown', e => {
        drag = { x: e.clientX, y: e.clientY, pan: e.button !== 0 || e.shiftKey };
        canvas.setPointerCapture(e.pointerId);
    });
    canvas.addEventListener('pointermove', e => {
        if (!drag) return;
        const dx = e.clientX - drag.x, dy = e.clientY - drag.y;
        drag.x = e.clientX; drag.y = e.clientY;
        if (drag.pan) {
            const scale = distance * 0.0015;
            const right = [Math.cos(yaw), 0, -Math.sin(yaw)];
            const up = [-Math.sin(pitch) * Math.sin(yaw), Math.cos(pitch), -Math.sin(pitch) * Math.cos(yaw)];
            for (let i = 0; i < 3; i++) target[i] += (-dx * right[i] + dy * up[i]) * scale;
        } else {
            yaw -= dx * 0.008;
            pitch = Math.max(-1.55, Math.min(1.55, pitch + dy * 0.008));
        }
        requestDraw();
    });
    canvas.addEventListener('pointerup', () => { drag = null; });
    canvas.addEventListener('wheel', e => {
        e.preventDefault();
        distance = Math.max(radius * 0.01, Math.min(radius * 100, distance * Math.exp(e.deltaY * 0.001)));
        requestDraw();
    }, { passive: false });
    new ResizeObserver(requestDraw).observe(canvas);

    function toggle(id, apply) {
        const btn = document.getElementById(id);
        btn.addEventListener('click', () => { btn.classList.toggle('on', apply()); requestDraw(); });
    }
    toggle('texBtn', () => (useTextures = !useTextures));
    toggle('wireBtn', () => (wireframe = !wireframe));
    toggle('normalBtn', () => (showNormals = !showNormals));
    document.getElementById('resetBtn').addEventListener('click', () => frame());
    document.getElementById('bgBtn').addEventListener('click', () => {
        bgState = (bgState + 1) % 3;
        const stage = document.getElementById('stage');
        stage.classList.remove('bg-checker', 'bg-dark', 'bg-light');
        stage.classList.add(['bg-checker', 'bg-dark', 'bg-light'][bgState]);
    });
    const exportBtn = document.getElementById('exportBtn');
    exportBtn.addEventListener('click', () => vscode.postMessage({ type: 'export' }));

    // ---- the Textures tab: every texture the materials use, as a grid ----

    const grid = document.getElementById('grid');
    const texFilter = document.getElementById('texFilter');
    const texGroup = document.getElementById('texGroup');
    const texSize = document.getElementById('texSize');
    let activeTab = 'model';
    let allTextures = null;        // { order, details, urls, missing, error } once loaded
    let allRequested = false;

    function showTab(tab) {
        activeTab = tab;
        document.querySelectorAll('.tab').forEach(b => b.classList.toggle('active', b.dataset.tab === tab));
        document.getElementById('modelTab').classList.toggle('hidden-tab', tab !== 'model');
        document.getElementById('texturesTab').classList.toggle('hidden-tab', tab !== 'textures');
        if (tab === 'textures') requestAllTextures();
        else requestDraw();
    }
    document.querySelectorAll('.tab').forEach(b => b.addEventListener('click', () => showTab(b.dataset.tab)));

    function requestAllTextures() {
        if (allRequested || !currentInfo) return;
        allRequested = true;
        grid.innerHTML = '<div class="grid-note">Loading textures...</div>';
        vscode.postMessage({ type: 'allTextures' });
    }

    function resetAllTextures() {
        if (allTextures) for (const url of Object.values(allTextures.urls)) URL.revokeObjectURL(url);
        allTextures = null;
        allRequested = false;
    }

    // The texture names the materials list, before the host has said anything about them.
    // The textures the grid will show: the materials' own, then those texture pattern animations switch in.
    function referencedTextures(info) {
        const names = new Set();
        for (const m of info.models) for (const mat of m.materials) for (const t of mat.textures) names.add(t.name);
        for (const p of info.texturePatterns || []) for (const t of p.tracks) for (const k of t.keys) names.add(p.textures[k[1]]);
        return names;
    }

    function tileHtml(name) {
        const d = allTextures.details[name] || { source: 'missing', uses: [] };
        const url = allTextures.urls[name];
        const reason = allTextures.missing[name];
        const openable = !!d.path && !!url;
        const small = d.width && d.height && Math.max(d.width, d.height) < 128;
        const thumb = url
            ? '<img src="' + url + '" alt="">'
            : '<div class="none">' + esc(d.source === 'missing' ? 'Not found' : 'Can\\'t show') + (reason && reason !== 'not found' ? '<br><span class="muted">' + esc(reason) + '</span>' : '') + '</div>';
        const meta = [];
        if (d.width) meta.push(d.width + '\\u00d7' + d.height + (d.layers > 1 ? ' \\u00d7 ' + d.layers + ' layers' : ''));
        if (d.format) meta.push(esc(d.format));
        if (d.mips) meta.push(d.mips + ' mip' + (d.mips === 1 ? '' : 's'));
        const where = d.romfsPath ? (d.mod ? 'mod: ' : '') + esc(d.romfsPath) : d.source === 'bntx' ? 'embedded BNTX' : '';
        const uses = (d.uses || []).map(u => esc(u.material) + ' <span class="muted">' + esc(u.sampler || '?') + '</span>'
            + (u.animation ? ' <span class="muted" title="Switched in by this texture pattern animation">\\u00b7 ' + esc(u.animation) + '</span>' : ''));
        const title = name + (openable ? '\\nClick to open in the texture viewer' : d.source === 'bntx' && !d.path ? '\\nEmbedded in this BFRES' : '');
        return '<div class="tile' + (openable ? ' openable' : '') + (d.mod ? ' mod' : '') + '" data-name="' + esc(name) + '" title="' + esc(title) + '">'
            + '<div class="thumb' + (small ? '' : ' big') + '">' + thumb + '</div>'
            + '<div class="tile-info">'
            + '<div class="tile-name">' + esc(name) + '</div>'
            + (meta.length ? '<div class="tile-meta">' + meta.join(' \\u00b7 ') + '</div>' : '')
            + (where ? '<div class="tile-meta">' + where + '</div>' : '')
            + '<div class="tile-meta">' + (uses.length ? uses.join('<br>') : 'not used by a material') + '</div>'
            + '</div></div>';
    }

    function renderGrid() {
        if (!allTextures) return;
        grid.style.setProperty('--tile', texSize.value + 'px');
        if (allTextures.error) {
            grid.innerHTML = '<div class="grid-note warn">Textures could not be loaded: ' + esc(allTextures.error) + '</div>';
            return;
        }
        const filter = texFilter.value.trim().toLowerCase();
        const matches = name => {
            if (!filter) return true;
            if (name.toLowerCase().includes(filter)) return true;
            const d = allTextures.details[name];
            return !!d && (d.uses || []).some(u => u.material.toLowerCase().includes(filter) || (u.sampler || '').toLowerCase().includes(filter));
        };
        const names = allTextures.order.filter(matches);
        if (!allTextures.order.length) { grid.innerHTML = '<div class="grid-note">This model\\'s materials use no textures.</div>'; return; }
        if (!names.length) { grid.innerHTML = '<div class="grid-note">No textures match.</div>'; return; }

        const mode = texGroup.value;
        if (mode === 'none') { grid.innerHTML = names.map(tileHtml).join(''); return; }

        // A texture shows under every material (or sampler) that uses it.
        const groups = new Map();
        for (const name of names) {
            const uses = (allTextures.details[name] || {}).uses || [];
            const keys = uses.length ? [...new Set(uses.map(u => mode === 'material' ? u.material : (u.sampler || '?')))] : ['Not used by a material'];
            for (const key of keys) {
                if (!groups.has(key)) groups.set(key, []);
                groups.get(key).push(name);
            }
        }
        const keys = [...groups.keys()];
        if (mode === 'sampler') keys.sort();
        grid.innerHTML = keys.map(key => '<div class="group-title">' + esc(key) + ' <span class="muted">(' + groups.get(key).length + ')</span></div>'
            + groups.get(key).map(tileHtml).join('')).join('');
    }

    texFilter.addEventListener('input', renderGrid);
    texGroup.addEventListener('change', renderGrid);
    texSize.addEventListener('change', renderGrid);
    grid.addEventListener('click', event => {
        const tile = event.target.closest('.tile.openable');
        if (tile) vscode.postMessage({ type: 'openTexture', name: tile.dataset.name });
    });

    // Right-click a tile: open it, or copy the romfs's file into the active project.
    let menu = null;
    function closeMenu() { if (menu) { menu.remove(); menu = null; } }
    grid.addEventListener('contextmenu', event => {
        const tile = event.target.closest('.tile');
        if (!tile) return;
        event.preventDefault();
        closeMenu();
        const name = tile.dataset.name;
        const inRomfs = tile.classList.contains('openable');
        const why = inRomfs ? '' : ' title="Only a texture from the romfs can be"';
        menu = document.createElement('div');
        menu.className = 'menu';
        menu.innerHTML = '<div class="menu-item' + (inRomfs ? '' : ' disabled') + '" data-action="openTexture"' + why + '>Open in Texture Viewer</div>'
            + '<div class="menu-item' + (inRomfs && !tile.classList.contains('mod') ? '' : ' disabled') + '" data-action="addTextureToActiveProject"'
            + (tile.classList.contains('mod') ? ' title="Already in this mod"' : why) + '>Add to Active Project</div>';
        document.body.appendChild(menu);
        const box = menu.getBoundingClientRect();
        menu.style.left = Math.min(event.clientX, window.innerWidth - box.width - 4) + 'px';
        menu.style.top = Math.min(event.clientY, window.innerHeight - box.height - 4) + 'px';
        menu.addEventListener('click', e => {
            const item = e.target.closest('.menu-item');
            if (!item || item.classList.contains('disabled')) return;
            vscode.postMessage({ type: item.dataset.action, name });
            closeMenu();
        });
    });
    document.addEventListener('mousedown', e => { if (menu && !menu.contains(e.target)) closeMenu(); });
    document.addEventListener('keydown', e => { if (e.key === 'Escape') closeMenu(); });
    window.addEventListener('blur', closeMenu);
    window.addEventListener('scroll', closeMenu, true);

    // ---- messages ----

    let currentInfo = null;
    window.addEventListener('message', async event => {
        try {
            await handle(event.data);
        } catch (e) {
            setOverlay('The model could not be shown: ' + (e && e.message ? e.message : String(e)), true);
        }
    });

    // Draws a material shown or hidden and ticks its box to match.
    function setMaterialVisible(modelName, materialName, visible) {
        const model = currentInfo && currentInfo.models.find(m => m.name === modelName);
        const mat = model && model.materials.find(x => x.name === materialName);
        if (!mat) return;
        mat.visible = visible;
        const modelIndex = currentInfo.models.indexOf(model);
        for (const box of props.querySelectorAll('input[data-material-model="' + modelIndex + '"]')) {
            if (box.dataset.material !== materialName) continue;
            box.checked = visible;
            box.disabled = READ_ONLY;
            box.closest('tr').classList.toggle('hidden', !visible);
        }
        requestDraw();
    }

    async function handle(message) {
        if (message.type === 'materialVisible') {
            setMaterialVisible(message.model, message.material, message.visible);
            return;
        }
        if (message.type === 'model') {
            currentInfo = message.info;
            patterns = message.info.texturePatterns || [];
            patternIndex = -1;
            patternFrame = 0;
            playing = false;
            textures = {};
            missingTextures = {};
            textureNote = '';
            selected = -1;
            if (gl) upload(message.info, message.geometry);
            renderProps(message.info);
            exportBtn.disabled = false;
            const drawable = shapes.filter(s => s.vao).length;
            if (message.info.models.length === 0) setOverlay('This BFRES has no models (it holds animations or other data; see the list on the right).');
            else if (shapes.length === 0) setOverlay('This BFRES has no shapes to draw (it holds a skeleton or other data; see the list on the right).');
            else if (drawable === 0) setOverlay('None of the shapes in this model can be drawn.', true);
            else setOverlay('');
            frame(message.info.bounds);
            const count = referencedTextures(message.info).size;
            document.getElementById('texCount').textContent = count ? String(count) : '';
            resetAllTextures();
            if (activeTab === 'textures') requestAllTextures();
        } else if (message.type === 'allTextures') {
            const urls = {};
            for (const [name, data] of Object.entries(message.thumbnails || {})) {
                try { urls[name] = URL.createObjectURL(new Blob([toBytes(data)], { type: 'image/png' })); } catch { /* shown as missing */ }
            }
            allTextures = { order: message.order || [], details: message.details || {}, urls, missing: message.missing || {}, error: message.error };
            // The grid's own list is the final word (it also has textures only an embedded BNTX holds).
            if (!message.error) document.getElementById('texCount').textContent = allTextures.order.length ? String(allTextures.order.length) : '';
            renderGrid();
        } else if (message.type === 'textures') {
            missingTextures = message.missing || {};
            if (message.error) textureNote = 'Textures could not be loaded: ' + message.error;
            if (gl) await Promise.all(Object.entries(message.textures || {}).map(([name, data]) => loadTexture(name, data)));
            if (currentInfo) renderProps(currentInfo);
            requestDraw();
        } else if (message.type === 'error') {
            setOverlay(message.message, true);
        }
    }

    vscode.postMessage({ type: 'ready' });
})();
</script>
</body>
</html>`;
}

function escapeHtml(value: string): string {
    return value.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;');
}
