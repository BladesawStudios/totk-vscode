import * as fs from 'fs';
import * as path from 'path';
import initSqlJs from 'sql.js';
import { isArchiveFileName } from './archives';

let extensionPath: string | undefined;

export function setExtensionPath(extPath: string): void {
    extensionPath = extPath;
}

function getWasmPath(): string | undefined {
    const candidates: string[] = [];
    if (extensionPath) {
        candidates.push(path.join(extensionPath, 'node_modules', 'sql.js', 'dist', 'sql-wasm.wasm'));
    }
    try {
        const sqlJsDir = path.dirname(require.resolve('sql.js'));
        candidates.push(path.join(sqlJsDir, 'dist', 'sql-wasm.wasm'));
        candidates.push(path.join(sqlJsDir, 'sql-wasm.wasm'));
    } catch {
        // Pass
    }
    for (const candidate of candidates) {
        if (fs.existsSync(candidate)) {
            return candidate;
        }
    }
    return undefined;
}

/**
 * The search index, read out of SQLite once and kept in memory: a search is then a scan of one string with indexOf,
 * which is far quicker than a LIKE over every row.
 */
interface LoadedIndex {
    dbPath: string;
    root: string;
    /** Every indexed path, lowercase and sorted, each followed by a newline. */
    paths: string;
    /** Where each path starts in {@link paths}, with one more entry for the end. */
    pathStarts: Int32Array;
    /** The file name of each path, in the same order, each followed by a newline. */
    names: string;
    nameStarts: Int32Array;
    /** 1 for a path inside an archive. */
    insideArchive: Uint8Array;
}

let loaded: LoadedIndex | undefined;
let loading: { dbPath: string; promise: Promise<LoadedIndex | undefined> } | undefined;
let generation = 0;

function normalizeRoot(root: string): string {
    return root.replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
}

async function loadIndex(dbPath: string): Promise<LoadedIndex | undefined> {
    if (loaded?.dbPath === dbPath) {
        return loaded;
    }
    if (loading?.dbPath === dbPath) {
        return loading.promise;
    }

    const started = generation;
    const promise = (async () => {
        if (!fs.existsSync(dbPath)) {
            return undefined;
        }
        const wasmBinary = getWasmPath();
        const SQL = await initSqlJs(wasmBinary ? { locateFile: () => wasmBinary } : {});
        const index = await readIndex(new SQL.Database(fs.readFileSync(dbPath)), dbPath);
        // An index invalidated while it was being read is left for the next search to read again.
        if (started === generation) {
            loaded = index;
        }
        return index;
    })();
    loading = { dbPath, promise };
    try {
        return await promise;
    } finally {
        if (loading?.promise === promise) {
            loading = undefined;
        }
    }
}

// Reading the index takes about a second, so it gives way to the rest of the extension host every so many rows.
const ROWS_PER_SLICE = 65536;
const yieldToEventLoop = (): Promise<void> => new Promise((resolve) => setImmediate(resolve));

async function readIndex(db: import('sql.js').Database, dbPath: string): Promise<LoadedIndex | undefined> {
    try {
        const root = db.exec("SELECT value FROM meta WHERE key = 'root'")[0]?.values?.[0]?.[0];
        if (typeof root !== 'string') {
            return undefined;
        }

        const all: string[] = [];
        const stmt = db.prepare('SELECT path FROM files');
        try {
            while (stmt.step()) {
                all.push(String(stmt.get()[0] ?? '').toLowerCase());
                if (all.length % ROWS_PER_SLICE === 0) {
                    await yieldToEventLoop();
                }
            }
        } finally {
            stmt.free();
        }
        // Sorted, every path under a folder sits together, so the matches under a folder are found by binary search.
        all.sort();
        // Paths that differ only in case are one entry once lowercased.
        let unique = 0;
        for (let i = 0; i < all.length; i++) {
            if (i === 0 || all[i] !== all[unique - 1]) {
                all[unique++] = all[i]!;
            }
        }
        all.length = unique;

        const count = all.length;
        const pathStarts = new Int32Array(count + 1);
        const nameStarts = new Int32Array(count + 1);
        const insideArchive = new Uint8Array(count);
        const names: string[] = new Array(count);
        const insideByDir = new Map<string, boolean>();
        const isInsideArchive = (dir: string): boolean => {
            if (!dir) {
                return false;
            }
            let inside = insideByDir.get(dir);
            if (inside === undefined) {
                const slash = dir.lastIndexOf('/');
                inside = isArchiveFileName(dir.slice(slash + 1)) || isInsideArchive(slash < 0 ? '' : dir.slice(0, slash));
                insideByDir.set(dir, inside);
            }
            return inside;
        };

        // Sorted, an archive's contents come straight after it, so most rows are settled by the archive they start with.
        let archivePrefix = '';
        let lastDir: string | undefined;
        let lastDirInside = false;
        let pathOffset = 0;
        let nameOffset = 0;
        for (let i = 0; i < count; i++) {
            if (i > 0 && i % ROWS_PER_SLICE === 0) {
                await yieldToEventLoop();
            }
            const filePath = all[i]!;
            const slash = filePath.lastIndexOf('/');
            const name = filePath.slice(slash + 1);
            names[i] = name;

            let inside: boolean;
            if (archivePrefix && filePath.startsWith(archivePrefix)) {
                inside = true;
            } else {
                if (lastDir === undefined || slash !== lastDir.length || !filePath.startsWith(lastDir)) {
                    lastDir = slash < 0 ? '' : filePath.slice(0, slash);
                    lastDirInside = isInsideArchive(lastDir);
                }
                inside = lastDirInside;
                const next = all[i + 1];
                if (!inside && next !== undefined && next.charCodeAt(filePath.length) === 47 && next.startsWith(filePath) && isArchiveFileName(name)) {
                    archivePrefix = `${filePath}/`;
                }
            }
            insideArchive[i] = inside ? 1 : 0;
            pathStarts[i] = pathOffset;
            nameStarts[i] = nameOffset;
            pathOffset += filePath.length + 1;
            nameOffset += name.length + 1;
        }
        pathStarts[count] = pathOffset;
        nameStarts[count] = nameOffset;

        return {
            dbPath,
            root: normalizeRoot(root),
            paths: count ? `${all.join('\n')}\n` : '',
            pathStarts,
            names: count ? `${names.join('\n')}\n` : '',
            nameStarts,
            insideArchive,
        };
    } finally {
        db.close();
    }
}

/** The paths whose file name matched, as rows of the sorted index; keys are romfs-relative, lowercase and use '/'. */
export class RomfsSearchResult {
    constructor(
        private readonly index: LoadedIndex,
        private readonly rows: Int32Array,
    ) {}

    get count(): number {
        return this.rows.length;
    }

    /** Whether this file (or archive) matched. */
    hasFile(key: string): boolean {
        const i = this.lowerBound(key);
        return i < this.rows.length && this.pathAt(this.rows[i]!) === key;
    }

    /** Whether anything under this folder or archive matched. */
    hasMatchUnder(key: string): boolean {
        if (!key) {
            return this.rows.length > 0;
        }
        const prefix = `${key}/`;
        const i = this.lowerBound(prefix);
        return i < this.rows.length && this.index.paths.startsWith(prefix, this.index.pathStarts[this.rows[i]!]!);
    }

    /** Whether a folder or archive this sits in matched by its own name. */
    hasMatchedAncestor(key: string): boolean {
        for (let cursor = key.lastIndexOf('/'); cursor > 0; cursor = key.lastIndexOf('/', cursor - 1)) {
            if (this.hasFile(key.slice(0, cursor))) {
                return true;
            }
        }
        return false;
    }

    private pathAt(row: number): string {
        return this.index.paths.slice(this.index.pathStarts[row]!, this.index.pathStarts[row + 1]! - 1);
    }

    /** The first matched row whose path is not before this key. */
    private lowerBound(key: string): number {
        let low = 0;
        let high = this.rows.length;
        while (low < high) {
            const mid = (low + high) >>> 1;
            if (this.pathAt(this.rows[mid]!) < key) {
                low = mid + 1;
            } else {
                high = mid;
            }
        }
        return low;
    }
}

function search(index: LoadedIndex, needle: string, topLevelOnly: boolean): Int32Array {
    const { names, nameStarts, insideArchive } = index;
    const rows: number[] = [];
    let row = 0;
    // A needle never holds a newline, so each hit lies within one name; the search then moves on to the next name.
    for (let pos = names.indexOf(needle); pos !== -1; pos = names.indexOf(needle, nameStarts[row + 1]!)) {
        while (nameStarts[row + 1]! <= pos) {
            row++;
        }
        // A top-level search matches loose files and archives by name, but not the files inside archives.
        if (!topLevelOnly || !insideArchive[row]) {
            rows.push(row);
        }
    }
    return Int32Array.from(rows);
}

/** Reads the index into memory ahead of the first search. */
export async function warmRomfsIndex(dbPath: string): Promise<void> {
    await loadIndex(dbPath);
}

export function isRomfsIndexLoaded(dbPath: string): boolean {
    return loaded?.dbPath === dbPath;
}

export async function queryRomfsIndex(
    dbPath: string,
    romfsPath: string,
    needle: string,
    topLevelOnly: boolean = false,
): Promise<RomfsSearchResult | undefined> {
    if (!needle || needle.includes('\n')) {
        return undefined;
    }

    const index = await loadIndex(dbPath);
    if (!index || index.root !== normalizeRoot(romfsPath)) {
        return undefined;
    }

    return new RomfsSearchResult(index, search(index, needle, topLevelOnly));
}

export function invalidateRomfsIndex(): void {
    generation++;
    loaded = undefined;
    loading = undefined;
}
