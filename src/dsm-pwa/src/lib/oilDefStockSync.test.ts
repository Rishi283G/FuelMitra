import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { db } from './db';
import { supabase } from './supabase';
import {
  syncProductListAndStockDirect,
  refreshAndLoadShiftProductsAndStock,
} from './productSync';

vi.mock('./db', () => {
  const createTable = () => {
    const store = new Map<any, any>();
    return {
      clear: vi.fn().mockImplementation(async () => {
        store.clear();
      }),
      put: vi.fn().mockImplementation(async (item: any) => {
        const key = item.id ?? item.productId;
        store.set(key, item);
      }),
      toArray: vi.fn().mockImplementation(async () => Array.from(store.values())),
      _store: store,
    };
  };

  const products = createTable();
  const stockBalances = createTable();

  return {
    db: {
      products,
      stockBalances,
      drafts: createTable(),
      submissions: createTable(),
      transaction: vi.fn().mockImplementation(async (_mode: string, _t1: any, _t2: any, cb: () => Promise<void>) => {
        await cb();
      }),
    },
  };
});

vi.mock('./supabase', () => ({
  supabase: {
    from: vi.fn(),
  },
}));

type QueryCapture = {
  table: string;
  filters: Record<string, any>;
  orders: Array<{ column: string; ascending: boolean }>;
  range?: [number, number];
};

describe('Oil & DEF Stock Synchronization Safeguards', () => {
  let localStorageMock: Record<string, string> = {};

  beforeEach(() => {
    localStorageMock = { current_station_id: 'MITALI-STN' };
    vi.stubGlobal('localStorage', {
      getItem: vi.fn((key: string) => localStorageMock[key] ?? null),
      setItem: vi.fn((key: string, val: string) => {
        localStorageMock[key] = String(val);
      }),
      removeItem: vi.fn((key: string) => {
        delete localStorageMock[key];
      }),
      clear: vi.fn(() => {
        localStorageMock = {};
      }),
    });
    vi.stubGlobal('navigator', { onLine: true });
    (db.products as any)._store.clear();
    (db.stockBalances as any)._store.clear();
    vi.clearAllMocks();
  });

  afterEach(() => {
    vi.clearAllMocks();
  });

  function mockSupabaseTables(
    handlers: {
      ProductMasters?: (q: QueryCapture) => { data: any; error: any };
      OilDefDailyLogs?: (q: QueryCapture) => { data: any; error: any };
      OilDefInventories?: (q: QueryCapture) => { data: any; error: any };
    },
    captured: QueryCapture[] = []
  ) {
    (supabase.from as any).mockImplementation((table: string) => {
      const state: QueryCapture = { table, filters: {}, orders: [] };
      const builder: any = {
        select: vi.fn().mockImplementation(() => builder),
        eq: vi.fn().mockImplementation((col: string, val: any) => {
          state.filters[col] = val;
          return builder;
        }),
        order: vi.fn().mockImplementation((col: string, opts?: { ascending?: boolean }) => {
          state.orders.push({ column: col, ascending: opts?.ascending ?? true });
          return builder;
        }),
        range: vi.fn().mockImplementation((from: number, to: number) => {
          state.range = [from, to];
          return builder;
        }),
        then: (resolve: any) => {
          captured.push({
            table: state.table,
            filters: { ...state.filters },
            orders: [...state.orders],
            range: state.range,
          });
          if (table === 'ProductMasters' && handlers.ProductMasters) {
            resolve(handlers.ProductMasters(state));
          } else if (table === 'OilDefDailyLogs' && handlers.OilDefDailyLogs) {
            resolve(handlers.OilDefDailyLogs(state));
          } else if (table === 'OilDefInventories' && handlers.OilDefInventories) {
            resolve(handlers.OilDefInventories(state));
          } else {
            resolve({ data: [], error: null });
          }
        },
      };
      return builder;
    });
  }

  it('orders same-day OilDefDailyLogs deterministically by LogDate DESC, local_id DESC, updated_at DESC', async () => {
    const captured: QueryCapture[] = [];
    mockSupabaseTables(
      {
        ProductMasters: () => ({
          data: [
            {
              local_id: 1,
              SyncGuid: '11111111-1111-1111-1111-111111111111',
              ProductName: 'Castrol CRB 20W40',
              Category: 'Oil',
              Unit: 'Bottles',
              DefaultSaleRate: 420,
              station_id: 'MITALI-STN',
            },
          ],
          error: null,
        }),
        OilDefDailyLogs: () => ({
          // Simulate arbitrary Postgres return order where earlier local_id=10 (RemainingStock=0)
          // even has a newer updated_at than local_id=25 (RemainingStock=20) on the same midnight LogDate
          data: [
            {
              ProductId: '11111111-1111-1111-1111-111111111111',
              LogDate: '2026-11-30T00:00:00',
              local_id: 10,
              updated_at: '2026-11-30T09:00:00Z',
              RemainingStock: 0,
            },
            {
              ProductId: '11111111-1111-1111-1111-111111111111',
              LogDate: '2026-11-30T00:00:00',
              local_id: 25,
              updated_at: '2026-11-30T08:00:00Z',
              RemainingStock: 20,
            },
            {
              ProductId: '11111111-1111-1111-1111-111111111111',
              LogDate: '2026-11-29T00:00:00',
              local_id: 99,
              updated_at: '2026-11-29T18:00:00Z',
              RemainingStock: 5,
            },
          ],
          error: null,
        }),
      },
      captured
    );

    await syncProductListAndStockDirect('MITALI-STN');

    const logQuery = captured.find((q) => q.table === 'OilDefDailyLogs');
    expect(logQuery?.orders).toEqual([
      { column: 'LogDate', ascending: false },
      { column: 'local_id', ascending: false },
      { column: 'updated_at', ascending: false },
    ]);

    const balances = await db.stockBalances.toArray();
    expect(balances).toEqual([{ productId: 1, remainingStock: 20 }]);
  });

  it('uses updated_at DESC only as tie-breaker when both LogDate and local_id tie or local_id is absent', async () => {
    mockSupabaseTables({
      ProductMasters: () => ({
        data: [
          {
            local_id: 2,
            SyncGuid: '22222222-2222-2222-2222-222222222222',
            ProductName: 'DEF 10L Can',
            Category: 'DEF',
            Unit: 'Bottles',
            DefaultSaleRate: 650,
          },
        ],
        error: null,
      }),
      OilDefDailyLogs: () => ({
        data: [
          {
            ProductId: '22222222-2222-2222-2222-222222222222',
            LogDate: '2026-11-30T00:00:00',
            updated_at: '2026-11-30T07:00:00Z',
            RemainingStock: 0,
          },
          {
            ProductId: '22222222-2222-2222-2222-222222222222',
            LogDate: '2026-11-30',
            updated_at: '2026-11-30T08:15:00Z',
            RemainingStock: 10,
          },
        ],
        error: null,
      }),
    });

    await syncProductListAndStockDirect('MITALI-STN');

    const balances = await db.stockBalances.toArray();
    expect(balances).toEqual([{ productId: 2, remainingStock: 10 }]);
  });

  it('falls back to current-year/current-month OilDefInventories.OpeningStock and replaces stale cached 0', async () => {
    const now = new Date();
    const expectedYear = now.getFullYear();
    const expectedMonth = now.getMonth() + 1;

    // Seed stale 0 in IndexedDB prior to sync
    await db.stockBalances.put({ productId: 1, remainingStock: 0 });
    await db.stockBalances.put({ productId: 2, remainingStock: 0 });

    const captured: QueryCapture[] = [];
    mockSupabaseTables(
      {
        ProductMasters: () => ({
          data: [
            {
              local_id: 1,
              SyncGuid: 'aaaa-1',
              ProductName: 'DEF Bulk',
              Category: 'DEF',
              Unit: 'Litres',
              DefaultSaleRate: 60,
            },
            {
              local_id: 2,
              SyncGuid: 'aaaa-2',
              ProductName: 'Servo Pride 15W40',
              Category: 'Oil',
              Unit: 'Litres',
              DefaultSaleRate: 380,
            },
          ],
          error: null,
        }),
        OilDefDailyLogs: () => ({ data: [], error: null }),
        OilDefInventories: () => ({
          data: [
            { ProductId: 'AAAA-1', OpeningStock: 20, Year: expectedYear, Month: expectedMonth },
            { ProductId: 'aaaa-2', OpeningStock: 40, Year: expectedYear, Month: expectedMonth },
          ],
          error: null,
        }),
      },
      captured
    );

    await syncProductListAndStockDirect('MITALI-STN');

    const invQuery = captured.find((q) => q.table === 'OilDefInventories');
    expect(invQuery).toBeDefined();
    expect(invQuery?.filters).toEqual({
      station_id: 'MITALI-STN',
      Year: expectedYear,
      Month: expectedMonth,
    });

    const balances = await db.stockBalances.toArray();
    expect(balances).toEqual([
      { productId: 1, remainingStock: 20 },
      { productId: 2, remainingStock: 40 },
    ]);
  });

  it('ensures latest OilDefDailyLogs.RemainingStock (including 0) always takes precedence over OpeningStock', async () => {
    const now = new Date();
    mockSupabaseTables({
      ProductMasters: () => ({
        data: [
          {
            local_id: 1,
            SyncGuid: 'guid-sold-out',
            ProductName: 'Sold Out Oil',
            Category: 'Oil',
            Unit: 'Bottles',
            DefaultSaleRate: 300,
          },
          {
            local_id: 2,
            SyncGuid: 'guid-active',
            ProductName: 'Active DEF',
            Category: 'DEF',
            Unit: 'Litres',
            DefaultSaleRate: 65,
          },
        ],
        error: null,
      }),
      OilDefDailyLogs: () => ({
        data: [
          {
            ProductId: 'guid-sold-out',
            LogDate: '2026-11-30T00:00:00',
            local_id: 50,
            RemainingStock: 0,
          },
          {
            ProductId: 'guid-active',
            LogDate: '2026-11-30T00:00:00',
            local_id: 51,
            RemainingStock: 18,
          },
        ],
        error: null,
      }),
      OilDefInventories: () => ({
        data: [
          { ProductId: 'guid-sold-out', OpeningStock: 100, Year: now.getFullYear(), Month: now.getMonth() + 1 },
          { ProductId: 'guid-active', OpeningStock: 999, Year: now.getFullYear(), Month: now.getMonth() + 1 },
        ],
        error: null,
      }),
    });

    await syncProductListAndStockDirect('MITALI-STN');

    const balances = await db.stockBalances.toArray();
    expect(balances).toEqual([
      { productId: 1, remainingStock: 0 },
      { productId: 2, remainingStock: 18 },
    ]);
  });

  it('matches products using case-insensitive normalized SyncGuid across logs and inventories', async () => {
    const now = new Date();
    mockSupabaseTables({
      ProductMasters: () => ({
        data: [
          {
            local_id: 11,
            SyncGuid: '  A1B2C3D4-0000-0000-0000-000000000011 ',
            ProductName: 'Castrol CRB 20W40',
            Category: 'Oil',
            Unit: 'Bottles',
            DefaultSaleRate: 420,
          },
          {
            local_id: 12,
            SyncGuid: 'a1b2c3d4-0000-0000-0000-000000000012',
            ProductName: 'DEF 10L Can',
            Category: 'DEF',
            Unit: 'Bottles',
            DefaultSaleRate: 650,
          },
        ],
        error: null,
      }),
      OilDefDailyLogs: () => ({
        data: [
          {
            ProductId: 'a1b2c3d4-0000-0000-0000-000000000011',
            LogDate: '2026-11-30',
            local_id: 5,
            RemainingStock: 20,
          },
        ],
        error: null,
      }),
      OilDefInventories: () => ({
        data: [
          {
            ProductId: 'A1B2C3D4-0000-0000-0000-000000000012',
            OpeningStock: 10,
            Year: now.getFullYear(),
            Month: now.getMonth() + 1,
          },
        ],
        error: null,
      }),
    });

    await syncProductListAndStockDirect('MITALI-STN');

    const balances = await db.stockBalances.toArray();
    expect(balances).toEqual([
      { productId: 11, remainingStock: 20 },
      { productId: 12, remainingStock: 10 },
    ]);
  });

  it('paginates OilDefDailyLogs beyond 1,000 rows until all active products resolve', async () => {
    const captured: QueryCapture[] = [];
    const page0Logs = Array.from({ length: 1000 }, (_, i) => ({
      ProductId: 'guid-frequent',
      LogDate: '2026-11-30T00:00:00',
      local_id: 2000 - i,
      RemainingStock: i === 0 ? 20 : 19,
    }));
    const page1Logs = [
      {
        ProductId: 'guid-rare',
        LogDate: '2026-10-15T00:00:00',
        local_id: 42,
        RemainingStock: 40,
      },
    ];

    mockSupabaseTables(
      {
        ProductMasters: () => ({
          data: [
            {
              local_id: 1,
              SyncGuid: 'guid-frequent',
              ProductName: 'Castrol CRB 20W40',
              Category: 'Oil',
              Unit: 'Bottles',
              DefaultSaleRate: 420,
            },
            {
              local_id: 2,
              SyncGuid: 'guid-rare',
              ProductName: 'Servo Pride 15W40',
              Category: 'Oil',
              Unit: 'Litres',
              DefaultSaleRate: 380,
            },
          ],
          error: null,
        }),
        OilDefDailyLogs: (q) => {
          const from = q.range?.[0] ?? 0;
          return {
            data: from === 0 ? page0Logs : page1Logs,
            error: null,
          };
        },
      },
      captured
    );

    await syncProductListAndStockDirect('MITALI-STN');

    const logQueries = captured.filter((q) => q.table === 'OilDefDailyLogs');
    expect(logQueries.length).toBe(2);
    expect(logQueries[0].range).toEqual([0, 999]);
    expect(logQueries[1].range).toEqual([1000, 1999]);

    const balances = await db.stockBalances.toArray();
    expect(balances).toEqual([
      { productId: 1, remainingStock: 20 },
      { productId: 2, remainingStock: 40 },
    ]);
  });

  it('syncs all 4 Mitali-style products with distinct units and does not duplicate on repeated syncs', async () => {
    mockSupabaseTables({
      ProductMasters: () => ({
        data: [
          { local_id: 1, SyncGuid: 'g-1', ProductName: 'Castrol CRB 20W40', Category: 'Oil', Unit: 'Bottles', DefaultSaleRate: 420 },
          { local_id: 2, SyncGuid: 'g-2', ProductName: 'DEF 10L Can', Category: 'DEF', Unit: 'Bottles', DefaultSaleRate: 650 },
          { local_id: 3, SyncGuid: 'g-3', ProductName: 'DEF Bulk', Category: 'DEF', Unit: 'Litres', DefaultSaleRate: 60 },
          { local_id: 4, SyncGuid: 'g-4', ProductName: 'Servo Pride 15W40', Category: 'Oil', Unit: 'Litres', DefaultSaleRate: 380 },
        ],
        error: null,
      }),
      OilDefDailyLogs: () => ({
        data: [
          { ProductId: 'g-1', LogDate: '2026-11-30', local_id: 1, RemainingStock: 20 },
          { ProductId: 'g-2', LogDate: '2026-11-30', local_id: 2, RemainingStock: 10 },
          { ProductId: 'g-3', LogDate: '2026-11-30', local_id: 3, RemainingStock: 20 },
          { ProductId: 'g-4', LogDate: '2026-11-30', local_id: 4, RemainingStock: 40 },
        ],
        error: null,
      }),
    });

    await syncProductListAndStockDirect('MITALI-STN');
    await syncProductListAndStockDirect('MITALI-STN');

    const products = await db.products.toArray();
    const balances = await db.stockBalances.toArray();

    expect(products).toHaveLength(4);
    expect(products.map((p) => ({ id: p.id, unit: p.unit }))).toEqual([
      { id: 1, unit: 'Bottles' },
      { id: 2, unit: 'Bottles' },
      { id: 3, unit: 'Litres' },
      { id: 4, unit: 'Litres' },
    ]);
    expect(balances).toEqual([
      { productId: 1, remainingStock: 20 },
      { productId: 2, remainingStock: 10 },
      { productId: 3, remainingStock: 20 },
      { productId: 4, remainingStock: 40 },
    ]);
  });

  it('refreshes stock on Shift Entry mount when online, coalescing concurrent calls and updating stale 0 cache', async () => {
    // Previously cached 0 in IndexedDB
    await db.products.put({ id: 1, productName: 'Castrol CRB 20W40', category: 'Oil', unit: 'Bottles', defaultSaleRate: 420 });
    await db.stockBalances.put({ productId: 1, remainingStock: 0 });

    let productQueryCount = 0;
    mockSupabaseTables({
      ProductMasters: () => {
        productQueryCount++;
        return {
          data: [
            { local_id: 1, SyncGuid: 'g-1', ProductName: 'Castrol CRB 20W40', Category: 'Oil', Unit: 'Bottles', DefaultSaleRate: 420 },
          ],
          error: null,
        };
      },
      OilDefDailyLogs: () => ({
        data: [{ ProductId: 'g-1', LogDate: '2026-11-30', local_id: 8, RemainingStock: 20 }],
        error: null,
      }),
    });

    const [r1, r2] = await Promise.all([
      refreshAndLoadShiftProductsAndStock('MITALI-STN', true),
      refreshAndLoadShiftProductsAndStock('MITALI-STN', true),
    ]);

    expect(productQueryCount).toBe(1);
    expect(r1.syncedFromServer).toBe(true);
    expect(r2.syncedFromServer).toBe(true);
    expect(r1.stockMap[1]).toBe(20);
    expect(r2.stockMap[1]).toBe(20);
  });

  it('preserves offline IndexedDB stock without querying Supabase when network is offline', async () => {
    vi.stubGlobal('navigator', { onLine: false });
    await db.products.put({ id: 3, productName: 'DEF Bulk', category: 'DEF', unit: 'Litres', defaultSaleRate: 60 });
    await db.stockBalances.put({ productId: 3, remainingStock: 20 });

    const result = await refreshAndLoadShiftProductsAndStock('MITALI-STN', false);

    expect(supabase.from).not.toHaveBeenCalled();
    expect(result.syncedFromServer).toBe(false);
    expect(result.products).toHaveLength(1);
    expect(result.stockMap[3]).toBe(20);
  });

  it('clears previous station products/stock when switching stations even if new station returns 0 products', async () => {
    localStorageMock['current_station_id'] = 'DEFOIL';
    localStorageMock['products_cache_station_id'] = 'OILDEF';
    await db.products.put({ id: 1, productName: 'Castrol CRB 20W40', category: 'Oil', unit: 'Bottle', defaultSaleRate: 350 });
    await db.stockBalances.put({ productId: 1, remainingStock: 0 });

    mockSupabaseTables({
      ProductMasters: () => ({ data: [], error: null }),
    });

    const result = await refreshAndLoadShiftProductsAndStock('DEFOIL', true);

    expect(result.products).toEqual([]);
    expect(result.stockMap).toEqual({});
    expect(localStorageMock['products_cache_station_id']).toBeUndefined();
  });
});
