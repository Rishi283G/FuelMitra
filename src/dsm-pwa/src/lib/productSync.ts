import { db, type CachedProduct } from './db';
import { supabase } from './supabase';

/**
 * Per-station mutex map to prevent concurrent overlapping synchronization runs for the same station.
 * Simultaneous calls for the same station coalesce to the same shared in-flight promise.
 * Distinct stations synchronize independently and never block, share, or skip each other's synchronization.
 */
const activeSyncPromisesByStation = new Map<string, Promise<void>>();

const OIL_DEF_LOGS_PAGE_SIZE = 1000;
const OIL_DEF_LOGS_MAX_PAGES = 50;
export const PRODUCTS_CACHE_STATION_KEY = 'products_cache_station_id';

async function clearProductCacheIfStationMismatch(activeStationId: string): Promise<void> {
  if (typeof localStorage === 'undefined' || !activeStationId) return;
  const cachedStation = (localStorage.getItem(PRODUCTS_CACHE_STATION_KEY) || '').trim();
  if (cachedStation && cachedStation.toLowerCase() !== activeStationId.trim().toLowerCase()) {
    await db.transaction('rw', db.products, db.stockBalances, async () => {
      await db.products.clear();
      await db.stockBalances.clear();
    });
    localStorage.removeItem(PRODUCTS_CACHE_STATION_KEY);
  }
}

interface RankedStockEntry {
  remainingStock: number;
  logDateMs: number;
  localId: number | null;
  updatedAtMs: number;
}

function parseLogDateMs(raw: unknown): number {
  if (raw === null || raw === undefined) return Number.NEGATIVE_INFINITY;
  const str = String(raw).trim();
  if (!str) return Number.NEGATIVE_INFINITY;
  if (/^\d{4}-\d{2}-\d{2}$/.test(str)) {
    const ms = Date.parse(`${str}T00:00:00Z`);
    return Number.isFinite(ms) ? ms : Number.NEGATIVE_INFINITY;
  }
  if (/^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?$/.test(str)) {
    const ms = Date.parse(`${str.replace(' ', 'T')}Z`);
    return Number.isFinite(ms) ? ms : Number.NEGATIVE_INFINITY;
  }
  const ms = Date.parse(str);
  return Number.isFinite(ms) ? ms : Number.NEGATIVE_INFINITY;
}

function parseTimestampMs(raw: unknown): number {
  if (raw === null || raw === undefined) return Number.NEGATIVE_INFINITY;
  const str = String(raw).trim();
  if (!str) return Number.NEGATIVE_INFINITY;
  const ms = Date.parse(str);
  return Number.isFinite(ms) ? ms : Number.NEGATIVE_INFINITY;
}

function parsePositiveInt(raw: unknown): number | null {
  if (raw === null || raw === undefined || raw === '') return null;
  const num = Number(raw);
  return Number.isInteger(num) && num > 0 ? num : null;
}

function normalizeGuid(raw: unknown): string | undefined {
  if (typeof raw !== 'string') return undefined;
  const cleaned = raw.trim().toLowerCase();
  return cleaned || undefined;
}

function isCandidateLogNewer(candidate: RankedStockEntry, currentBest: RankedStockEntry): boolean {
  if (candidate.logDateMs !== currentBest.logDateMs) {
    return candidate.logDateMs > currentBest.logDateMs;
  }
  if (candidate.localId !== null && currentBest.localId !== null && candidate.localId !== currentBest.localId) {
    return candidate.localId > currentBest.localId;
  }
  if (candidate.localId !== null && currentBest.localId === null) return true;
  if (candidate.localId === null && currentBest.localId !== null) return false;
  if (candidate.updatedAtMs !== currentBest.updatedAtMs) {
    return candidate.updatedAtMs > currentBest.updatedAtMs;
  }
  return false;
}

/**
 * Authoritative synchronization of ProductMasters, OilDefDailyLogs, and OilDefInventories into Dexie IndexedDB.
 * Enforces:
 * 1. Station isolation: Scoped strictly to effectiveStationId (aborts safely if absent).
 * 2. Remote schema compatibility: Queries actual Supabase columns (local_id, SyncGuid, etc.).
 * 3. Deterministic latest-log selection: LogDate DESC, local_id DESC, updated_at DESC, with >1000 row pagination.
 * 4. Monthly OpeningStock parity: Falls back to OilDefInventories.OpeningStock for current year/month when no logs exist.
 * 5. Atomic cache replacement: Verifies payload validity before clearing local Dexie tables.
 * 6. Flexible Stock mapping: Resolves remaining stock by normalized SyncGuid and integer ProductId.
 * 7. Per-station concurrency safety: Coalesces concurrent calls per station without cross-station interference.
 * 8. Failure preservation: If product or stock queries fail, preserves existing local caches.
 */
export async function syncProductListAndStockDirect(stationIdOverride?: string): Promise<void> {
  if (typeof navigator !== 'undefined' && navigator.onLine === false) return;

  const effectiveStationId = (
    stationIdOverride ||
    (typeof localStorage !== 'undefined' ? localStorage.getItem('current_station_id') : null) ||
    (typeof localStorage !== 'undefined' ? localStorage.getItem('last_station_id') : null) ||
    ''
  ).trim();

  if (!effectiveStationId) {
    console.warn('[syncProductListAndStock] Skipping product sync: No authenticated station_id available.');
    return;
  }

  const existingPromise = activeSyncPromisesByStation.get(effectiveStationId);
  if (existingPromise) {
    return existingPromise;
  }

  const syncOperation = async () => {
    try {
      await clearProductCacheIfStationMismatch(effectiveStationId);

      // 1. Fetch active products scoped to this station
      const { data: products, error: pErr } = await supabase
        .from('ProductMasters')
        .select('local_id, SyncGuid, ProductName, Category, Unit, DefaultSaleRate, station_id')
        .eq('station_id', effectiveStationId)
        .eq('IsActive', true);

      if (pErr) {
        console.error('[syncProductListAndStock] Failed to fetch ProductMasters from cloud:', pErr);
        return;
      }

      // Safeguard: validate products array. If empty or invalid, preserve local cache!
      if (!products || !Array.isArray(products) || products.length === 0) {
        console.warn(`[syncProductListAndStock] No active products returned for station ${effectiveStationId}. Preserving existing local cache.`);
        return;
      }

      // Validate and map product entities to integer IDs
      const validProducts: Array<{
        id: number;
        productName: string;
        category: string;
        unit: string;
        defaultSaleRate: number;
        syncGuid?: string;
      }> = [];

      for (const p of products) {
        const rawId = p.local_id ?? (p as any).Id ?? (p as any).id;
        const numId = Number(rawId);
        if (!Number.isInteger(numId) || numId <= 0) {
          console.warn('[syncProductListAndStock] Skipping invalid product record with non-positive integer ID:', p);
          continue;
        }

        validProducts.push({
          id: numId,
          productName: (p.ProductName || '').trim() || `Product ${numId}`,
          category: (p.Category || 'Oil').trim(),
          unit: (p.Unit || 'Litres').trim(),
          defaultSaleRate: Number(p.DefaultSaleRate) || 0,
          syncGuid: normalizeGuid(p.SyncGuid),
        });
      }

      if (validProducts.length === 0) {
        console.warn('[syncProductListAndStock] No valid products after ID verification. Preserving local cache.');
        return;
      }

      // 2. Fetch latest stock balances from OilDefDailyLogs (LogDate DESC, local_id DESC, updated_at DESC)
      // Paginate across >1000 rows until all active products have a resolved log or rows are exhausted.
      const bestByGuid: Record<string, RankedStockEntry> = {};
      const bestByLocalId: Record<number, RankedStockEntry> = {};

      const hasAllProductsInLogs = () =>
        validProducts.every(
          (vp) => (vp.syncGuid && bestByGuid[vp.syncGuid] !== undefined) || bestByLocalId[vp.id] !== undefined
        );

      for (let page = 0; page < OIL_DEF_LOGS_MAX_PAGES; page++) {
        let logsQuery: any = supabase
          .from('OilDefDailyLogs')
          .select('ProductId, RemainingStock, LogDate, local_id, updated_at, station_id')
          .eq('station_id', effectiveStationId)
          .order('LogDate', { ascending: false })
          .order('local_id', { ascending: false })
          .order('updated_at', { ascending: false });

        const supportsRange = typeof logsQuery.range === 'function';
        if (supportsRange) {
          const from = page * OIL_DEF_LOGS_PAGE_SIZE;
          const to = from + OIL_DEF_LOGS_PAGE_SIZE - 1;
          logsQuery = logsQuery.range(from, to);
        }

        const { data: logsPage, error: lErr } = await logsQuery;
        if (lErr) {
          console.error('[syncProductListAndStock] Failed to fetch OilDefDailyLogs from cloud:', lErr);
          // Abort to prevent clearing existing stock balances on remote fetch error
          return;
        }

        if (Array.isArray(logsPage)) {
          for (const log of logsPage) {
            const rawPid = log.ProductId;
            if (rawPid === null || rawPid === undefined) continue;
            if (log.RemainingStock === null || log.RemainingStock === undefined) continue;
            const remaining = Number(log.RemainingStock);
            if (!Number.isFinite(remaining)) continue;

            const candidate: RankedStockEntry = {
              remainingStock: remaining,
              logDateMs: parseLogDateMs(log.LogDate),
              localId: parsePositiveInt(log.local_id),
              updatedAtMs: parseTimestampMs(log.updated_at),
            };

            const numPid = parsePositiveInt(rawPid);
            if (numPid !== null) {
              const currentBest = bestByLocalId[numPid];
              if (!currentBest || isCandidateLogNewer(candidate, currentBest)) {
                bestByLocalId[numPid] = candidate;
              }
            } else {
              const normPid = normalizeGuid(String(rawPid));
              if (normPid) {
                const currentBest = bestByGuid[normPid];
                if (!currentBest || isCandidateLogNewer(candidate, currentBest)) {
                  bestByGuid[normPid] = candidate;
                }
              }
            }
          }
        }

        if (
          !supportsRange ||
          !Array.isArray(logsPage) ||
          logsPage.length < OIL_DEF_LOGS_PAGE_SIZE ||
          hasAllProductsInLogs()
        ) {
          break;
        }
      }

      // 3. For products without any OilDefDailyLogs row, check OilDefInventories.OpeningStock for current year/month
      const unresolvedProducts = validProducts.filter(
        (vp) => !(vp.syncGuid && bestByGuid[vp.syncGuid] !== undefined) && bestByLocalId[vp.id] === undefined
      );

      const invByGuid: Record<string, number> = {};
      const invByLocalId: Record<number, number> = {};

      if (unresolvedProducts.length > 0) {
        const now = new Date();
        const currentYear = now.getFullYear();
        const currentMonth = now.getMonth() + 1;

        const { data: inventories, error: invErr } = await supabase
          .from('OilDefInventories')
          .select('ProductId, OpeningStock, Year, Month, station_id')
          .eq('station_id', effectiveStationId)
          .eq('Year', currentYear)
          .eq('Month', currentMonth);

        if (invErr) {
          console.error('[syncProductListAndStock] Failed to fetch OilDefInventories from cloud:', invErr);
          return;
        }

        if (Array.isArray(inventories)) {
          for (const inv of inventories) {
            const rawPid = inv.ProductId;
            if (rawPid === null || rawPid === undefined) continue;
            if (inv.OpeningStock === null || inv.OpeningStock === undefined) continue;
            const openingStock = Number(inv.OpeningStock);
            if (!Number.isFinite(openingStock)) continue;

            const numPid = parsePositiveInt(rawPid);
            if (numPid !== null) {
              if (invByLocalId[numPid] === undefined) {
                invByLocalId[numPid] = openingStock;
              }
            } else {
              const normPid = normalizeGuid(String(rawPid));
              if (normPid && invByGuid[normPid] === undefined) {
                invByGuid[normPid] = openingStock;
              }
            }
          }
        }
      }

      // Read existing cached stock balances for fallback only when remote has neither logs nor monthly inventory
      const existingStocks = typeof db.stockBalances?.toArray === 'function'
        ? await db.stockBalances.toArray()
        : [];
      const existingStockMap = new Map<number, number>(
        existingStocks.map((s) => [s.productId, s.remainingStock])
      );

      // 4. Atomically replace products and stock balances in a single transaction
      await db.transaction('rw', db.products, db.stockBalances, async () => {
        await db.products.clear();
        await db.stockBalances.clear();

        for (const vp of validProducts) {
          await db.products.put({
            id: vp.id,
            productName: vp.productName,
            category: vp.category,
            unit: vp.unit,
            defaultSaleRate: vp.defaultSaleRate,
          });

          // Priority: latest OilDefDailyLogs (SyncGuid -> local_id) -> current-month OpeningStock (SyncGuid -> local_id) -> existing cached -> 0
          let stock: number;
          if (vp.syncGuid && bestByGuid[vp.syncGuid] !== undefined) {
            stock = bestByGuid[vp.syncGuid].remainingStock;
          } else if (bestByLocalId[vp.id] !== undefined) {
            stock = bestByLocalId[vp.id].remainingStock;
          } else if (vp.syncGuid && invByGuid[vp.syncGuid] !== undefined) {
            stock = invByGuid[vp.syncGuid];
          } else if (invByLocalId[vp.id] !== undefined) {
            stock = invByLocalId[vp.id];
          } else if (existingStockMap.has(vp.id)) {
            stock = existingStockMap.get(vp.id)!;
          } else {
            stock = 0;
          }

          await db.stockBalances.put({
            productId: vp.id,
            remainingStock: stock,
          });
        }
      });

      if (typeof localStorage !== 'undefined') {
        localStorage.setItem(PRODUCTS_CACHE_STATION_KEY, effectiveStationId);
      }
    } catch (err) {
      console.error('[syncProductListAndStock] Failed to sync product list and stock:', err);
    }
  };

  const syncPromise = syncOperation().finally(() => {
    activeSyncPromisesByStation.delete(effectiveStationId);
  });

  activeSyncPromisesByStation.set(effectiveStationId, syncPromise);

  return syncPromise;
}

/**
 * Refreshes product list and stock from Supabase when online with an active station ID
 * (reusing in-flight station coalescing), then reloads products and stock balances from IndexedDB.
 * When offline or lacking station context, loads directly from IndexedDB cache.
 */
export async function refreshAndLoadShiftProductsAndStock(
  stationId?: string,
  isOnline: boolean = typeof navigator === 'undefined' ? true : navigator.onLine !== false
): Promise<{
  products: CachedProduct[];
  stockMap: Record<number, number>;
  syncedFromServer: boolean;
}> {
  const cleanStation = (stationId || '').trim();
  let syncedFromServer = false;

  if (cleanStation) {
    await clearProductCacheIfStationMismatch(cleanStation);
  }

  if (isOnline && cleanStation) {
    await syncProductListAndStockDirect(cleanStation);
    syncedFromServer = true;
  }

  const products = typeof db.products?.toArray === 'function' ? await db.products.toArray() : [];
  const stocks = typeof db.stockBalances?.toArray === 'function' ? await db.stockBalances.toArray() : [];

  const stockMap: Record<number, number> = {};
  for (const s of stocks) {
    stockMap[s.productId] = s.remainingStock;
  }

  return { products, stockMap, syncedFromServer };
}
