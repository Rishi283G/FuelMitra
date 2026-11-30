import React, { createContext, useContext, useEffect, useState, useRef, useCallback } from 'react';
import { supabase, type DsmUserProfile } from '../lib/supabase';
import type { User } from '@supabase/supabase-js';
import { resetStationData } from '../lib/stationReset';
import { resolveActiveAssignments } from '../lib/dateUtils';

export function getScopedAuthEmail(inputEmailOrUsername: string, stationId: string): string {
  if (!inputEmailOrUsername) return '';

  const trimmedInput = inputEmailOrUsername.trim().toLowerCase();
  const cleanStation = (stationId || '').trim().toLowerCase().replace(/\s+/g, '_');

  if (cleanStation && (trimmedInput.startsWith(`${cleanStation}.`) || trimmedInput.startsWith(`${cleanStation}_`))) {
    return trimmedInput;
  }

  if (cleanStation) {
    if (trimmedInput.includes('@')) {
      const [user, domain] = trimmedInput.split('@');
      return `${cleanStation}.${user}@${domain}`;
    } else {
      return `${cleanStation}.${trimmedInput}@fuelpro.local`;
    }
  }

  if (trimmedInput.includes('@')) {
    return trimmedInput;
  }
  return `${trimmedInput}@fuelpro.local`;
}

interface AuthContextType {
  user: User | null;
  profile: DsmUserProfile | null;
  loading: boolean;
  isResetting: boolean;
  login: (email: string, password: string, stationId?: string) => Promise<string | null>;
  logout: () => Promise<void>;
  refreshProfile: () => Promise<void>;
}

const AuthContext = createContext<AuthContextType | null>(null);

type FetchProfileOutcome =
  | { status: 'found'; profile: DsmUserProfile }
  | { status: 'not_found'; profile: null }
  | { status: 'transient_error'; profile: null; error: string };

export function AuthProvider({ children }: { children: React.ReactNode }) {
  const [user, setUser] = useState<User | null>(null);
  const [profile, setProfile] = useState<DsmUserProfile | null>(null);
  const [loading, setLoading] = useState(true);
  const [isResetting, setIsResetting] = useState(false);

  async function fetchProfileOutcome(authUserId: string): Promise<FetchProfileOutcome> {
    try {
      const fullSelect =
        'SyncGuid, EmployeeCode, FullName, MobileNumber, station_id, DsmPumpAssignments(PumpId, ConnectedPumpId, ConnectedPumpIdsJson, ShiftType, AssignedDate, IsActive, station_id, local_id, SyncGuid)';
      const fallbackSelect =
        'SyncGuid, EmployeeCode, FullName, MobileNumber, station_id, DsmPumpAssignments(PumpId, ConnectedPumpId, ShiftType, AssignedDate, IsActive, station_id, local_id, SyncGuid)';

      let { data, error } = await supabase
        .from('DsmUsers')
        .select(fullSelect)
        .eq('AuthUserId', authUserId)
        .eq('IsActive', true);

      if (error && (String(error.message || '').includes('ConnectedPumpIdsJson') || String(error.code || '') === 'PGRST204')) {
        console.warn('[AUTH] ConnectedPumpIdsJson column missing in Supabase schema; retrying profile query without it.');
        const retry = await supabase
          .from('DsmUsers')
          .select(fallbackSelect)
          .eq('AuthUserId', authUserId)
          .eq('IsActive', true);
        data = retry.data as any;
        error = retry.error;
      }

      if (error) {
        console.warn('[AUTH] Transient profile fetch error:', error.message);
        return { status: 'transient_error', profile: null, error: error.message };
      }

      const rows = Array.isArray(data) ? data : (data ? [data] : []);
      if (rows.length === 0) {
        return { status: 'not_found', profile: null };
      }

      if (rows.length > 1) {
        console.warn('[AUTH] Multiple active DsmUsers rows detected for AuthUserId; pooling assignments safely.', {
          authUserId,
          count: rows.length,
          stations: rows.map((r: any) => r.station_id),
        });
      }

      const hintedStation = (localStorage.getItem('current_station_id') || localStorage.getItem('last_station_id') || '')
        .trim()
        .toLowerCase();
      const stationMatchedRows = hintedStation
        ? rows.filter((r: any) => (r.station_id || '').trim().toLowerCase() === hintedStation)
        : [];
      const primaryUser = (stationMatchedRows.length > 0 ? stationMatchedRows[0] : rows[0]) as any;
      const targetStation = (primaryUser.station_id || '').trim().toLowerCase();
      const sameStationUsers = rows.filter((r: any) => (r.station_id || '').trim().toLowerCase() === targetStation);

      const pooledAssignments: any[] = [];
      for (const u of sameStationUsers) {
        const list = (u as any).DsmPumpAssignments;
        if (Array.isArray(list)) {
          pooledAssignments.push(...list);
        }
      }

      const resolved = resolveActiveAssignments(pooledAssignments, primaryUser.station_id);
      const activeAssignment = resolved?.primary ?? null;
      const connectedPumps = resolved?.connectedPumps ?? [];

      return {
        status: 'found',
        profile: {
          id: primaryUser.SyncGuid,
          AuthUserId: authUserId,
          EmployeeCode: primaryUser.EmployeeCode,
          FullName: primaryUser.FullName,
          MobileNumber: primaryUser.MobileNumber,
          StationId: primaryUser.station_id,
          AssignedPump: activeAssignment ? activeAssignment.PumpId : null,
          ConnectedPump: connectedPumps.length > 0 ? connectedPumps[0] : (activeAssignment ? activeAssignment.ConnectedPumpId : null),
          ConnectedPumps: connectedPumps,
          AssignedShift: activeAssignment ? activeAssignment.ShiftType : null,
          AssignedDate: activeAssignment ? activeAssignment.AssignedDate : null,
        },
      };
    } catch (err: any) {
      console.warn('[AUTH] Unexpected profile fetch failure:', err?.message || err);
      return { status: 'transient_error', profile: null, error: String(err?.message || err || 'Unknown error') };
    }
  }

  useEffect(() => {
    supabase.auth.getSession().then(async ({ data: { session } }) => {
      const u = session?.user ?? null;
      setUser(u);
      if (u) {
        const res = await fetchProfileOutcome(u.id);
        if (res.status === 'found') {
          setProfile(res.profile);
        } else if (res.status === 'not_found') {
          setProfile(null);
        }
      }
      setLoading(false);
    });

    const { data: { subscription } } = supabase.auth.onAuthStateChange(async (event, session) => {
      const u = session?.user ?? null;
      setUser(u);
      if (u) {
        if (event === 'SIGNED_IN' || event === 'USER_UPDATED') {
          const res = await fetchProfileOutcome(u.id);
          if (res.status === 'found') {
            setProfile(res.profile);
          } else if (res.status === 'not_found') {
            setProfile(null);
          }
        }
      } else {
        setProfile(null);
      }
    });

    return () => subscription.unsubscribe();
  }, []);

  useEffect(() => {
    if (!profile || !profile.StationId) return;

    const cachedStationId = localStorage.getItem('current_station_id');
    if (cachedStationId && cachedStationId !== profile.StationId) {
      (async () => {
        setIsResetting(true);
        try {
          await resetStationData(profile.StationId);
        } catch (err) {
          console.error('Failed to reset station data:', err);
        } finally {
          setIsResetting(false);
        }
      })();
    } else if (!cachedStationId && profile.StationId) {
      localStorage.setItem('current_station_id', profile.StationId);
    }
  }, [profile?.StationId]);

  const deviceRegisteredRef = useRef(false);
  useEffect(() => {
    if (!profile || !profile.id || deviceRegisteredRef.current) return;
    deviceRegisteredRef.current = true;
    const dsmUserId = profile.id;
    const stationId = profile.StationId;

    async function registerDevice() {
      let deviceId = localStorage.getItem('dsm_device_id');
      if (!deviceId) {
        deviceId = typeof crypto.randomUUID === 'function'
          ? crypto.randomUUID()
          : Math.random().toString(36).substring(2) + Date.now().toString(36);
        localStorage.setItem('dsm_device_id', deviceId);
      }

      const userAgent = navigator.userAgent;
      let deviceName = 'PWA Client';
      if (userAgent.indexOf('Mobi') > -1) {
        deviceName = 'Mobile Device';
        if (userAgent.indexOf('iPhone') > -1) deviceName = 'iPhone';
        else if (userAgent.indexOf('Android') > -1) deviceName = 'Android Phone';
      } else {
        deviceName = 'Desktop Browser';
        if (userAgent.indexOf('Macintosh') > -1) deviceName = 'Mac';
        else if (userAgent.indexOf('Windows') > -1) deviceName = 'Windows PC';
      }

      try {
        const { data } = await supabase
          .from('DsmDevices')
          .select('SyncGuid')
          .eq('DeviceId', deviceId)
          .eq('DsmUserId', dsmUserId)
          .maybeSingle();

        const now = new Date().toISOString();
        if (data) {
          await supabase
            .from('DsmDevices')
            .update({
              DeviceName: deviceName,
              LastSeen: now,
              LastLogin: now
            })
            .eq('DeviceId', deviceId)
            .eq('DsmUserId', dsmUserId);
        } else {
          await supabase
            .from('DsmDevices')
            .insert({
              DsmUserId: dsmUserId,
              DeviceId: deviceId,
              DeviceName: deviceName,
              LastLogin: now,
              LastSeen: now,
              station_id: stationId,
              IsActive: true
            });
        }
      } catch (err) {
        // Silently catch device registration failures
      }
    }

    registerDevice();
  }, [profile?.id, profile?.StationId]);

  async function login(email: string, password: string, stationId?: string): Promise<string | null> {
    const effectiveStationId = (stationId || localStorage.getItem('current_station_id') || localStorage.getItem('last_station_id') || '').trim();
    const rawEmail = (email || '').replace(/[\u200B-\u200D\uFEFF]/g, '').trim();
    const scopedEmail = getScopedAuthEmail(rawEmail, effectiveStationId);

    // Redacted diagnostic metadata logging (strictly no passwords or credentials)
    console.info('[AUTH] SignIn attempt:', {
      hasStation: Boolean(effectiveStationId),
      hasAtSymbol: rawEmail.includes('@'),
      scopedLen: scopedEmail.length,
      pwLen: (password || '').length
    });

    let authRes = await supabase.auth.signInWithPassword({ email: scopedEmail, password });

    // Fallback: If scoped email login failed, try standard fallback candidates without modifying password
    if (authRes.error) {
      const candidates: string[] = [];
      if (rawEmail.includes('@') && rawEmail.toLowerCase() !== scopedEmail) {
        candidates.push(rawEmail.toLowerCase());
      } else if (!rawEmail.includes('@')) {
        const unscopedLocal = `${rawEmail.toLowerCase()}@fuelpro.local`;
        if (unscopedLocal !== scopedEmail) {
          candidates.push(unscopedLocal);
        }
      }

      for (const cand of candidates) {
        const fallbackRes = await supabase.auth.signInWithPassword({ email: cand, password });
        if (!fallbackRes.error) {
          authRes = fallbackRes;
          break;
        }
      }
    }

    if (authRes.error) {
      console.warn('[AUTH] SignIn failed:', { error: authRes.error.message });
      return authRes.error.message;
    }

    // Authoritative station identity is established only from validated user profile.
    // Store last_station_id solely as an input hint for the login screen.
    if (effectiveStationId) {
      localStorage.setItem('last_station_id', effectiveStationId);
    }
    return null;
  }

  async function logout(): Promise<void> {
    setProfile(null);
    setUser(null);
    sessionStorage.clear();
    await supabase.auth.signOut();
  }

  const refreshProfile = useCallback(async (): Promise<void> => {
    if (user) {
      const res = await fetchProfileOutcome(user.id);
      if (res.status === 'found') {
        setProfile(res.profile);
      } else if (res.status === 'not_found') {
        setProfile(null);
      }
    }
  }, [user?.id]);

  return (
    <AuthContext.Provider value={{ user, profile, loading, isResetting, login, logout, refreshProfile }}>
      {children}
    </AuthContext.Provider>
  );
}

export function useAuth() {
  const ctx = useContext(AuthContext);
  if (!ctx) throw new Error('useAuth must be used within AuthProvider');
  return ctx;
}
