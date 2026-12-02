import { useState, useEffect, useRef, useMemo } from "react";
import { useAuth } from "../contexts/AuthContext";
import { useSubmissionService } from "../hooks/useSubmissionService";
import { db, type DraftNozzleReading } from "../lib/db";
import { refreshAndLoadShiftProductsAndStock } from "../lib/productSync";
import { supabase } from "../lib/supabase";
import { parseAssignmentDateToYMD, getTodayYMD, formatYMDForDisplay } from "../lib/dateUtils";
import {
  fetchStationConfig,
  getDefaultStationConfig,
  sanitizeCachedStationConfig,
  validateNozzleRateResolution,
  reconcileNozzleRowRates,
  resolvePhonePeVisibility,
  isOtpEligibleType,
  isTidEligibleType,
  isManualOnlyType,
  type StationConfig,
  type OtpTransactionItem,
  type ManualTidTransactionItem,
} from "../lib/stationConfig";
import {
  buildShiftCollectionsKey,
  getShiftCollectionsDraft,
  saveShiftCollectionsDraft,
  clearShiftCollectionsDraftIfMatching,
  clearShiftCollectionsDraft,
  type ShiftCollectionsDraft,
} from "../lib/shiftCollectionDraftStore";
import { isUnambiguousStationDraft } from "../lib/draftCompatibility";
import {
  ArrowLeft,
  Send,
  AlertTriangle,
  CheckCircle2,
  Loader2,
  WifiOff,
  RefreshCw,
  Plus,
  KeyRound,
  Trash2,
  CreditCard,
  TrendingUp,
} from "lucide-react";

interface SubmitProps {
  onBack: () => void;
}

interface NozzleRow extends DraftNozzleReading {
  rowId: number;
  isOpeningReadOnly?: boolean;
  tankName?: string;
  rateError?: string;
}



interface KhandharePetroleumRow {
  name: string;
  vehicleNumber?: string;
  slipNumber: string;
  amount: number;
}

interface DsmQrPaymentRow {
  targetDsmName: string;
  amount: number;
  tid?: string;
  batch?: string;
  slot?: string;
}

interface ExpenseRow {
  description: string;
  amount: number;
}

interface DebtorRepaymentRow {
  debtorName: string;
  paymentMode: string;
  amount: number;
  notes?: string;
  dsmName: string;
}

export default function SubmitShiftScreen({ onBack }: SubmitProps) {
  const { profile } = useAuth();
  const { syncing, saveDraft, submitToSupabase } = useSubmissionService();
  const [isSubmitting, setIsSubmitting] = useState(false);
  const submittingRef = useRef(false);

  // Form State — pump & shift come from manager assignment, DSM cannot change them
  const pumpId = profile?.AssignedPump ?? 0;
  const connectedPumps = Array.isArray(profile?.ConnectedPumps)
    ? profile.ConnectedPumps
    : (profile?.ConnectedPump ? [profile.ConnectedPump] : []);
  const shiftType = profile?.AssignedShift ?? "A";
  const [shiftDate, setShiftDate] = useState(() => {
    return parseAssignmentDateToYMD(profile?.AssignedDate) || getTodayYMD();
  });

  useEffect(() => {
    const parsed = parseAssignmentDateToYMD(profile?.AssignedDate);
    if (parsed) {
      setShiftDate(parsed);
    }
  }, [profile?.AssignedDate]);

  const [notes, setNotes] = useState("");
  const [nozzleRows, setNozzleRows] = useState<NozzleRow[]>([]);

  // Cash Denomination states
  const [denom500, setDenom500] = useState<number>(0);
  const [denom200, setDenom200] = useState<number>(0);
  const [denom100, setDenom100] = useState<number>(0);
  const [denom50, setDenom50] = useState<number>(0);
  const [denom20, setDenom20] = useState<number>(0);
  const [denom10, setDenom10] = useState<number>(0);
  const [coins, setCoins] = useState<number>(0);
  const [cash2ScalarAmount, setCash2ScalarAmount] = useState<number>(0);

  // Creditors & Vehicles dropdown states
  const [creditorList, setCreditorList] = useState<
    { id: string; name: string }[]
  >([]);
  const [vehicleList, setVehicleList] = useState<
    { creditorId: string; vehicleNumber: string }[]
  >([]);
  const [selectedCreditorId, setSelectedCreditorId] = useState<string>("");

  // Debtor entry adding state
  const [newDebtorName, setNewDebtorName] = useState("");
  const [newDebtorAmount, setNewDebtorAmount] = useState("");
  const [newDebtorVehicle, setNewDebtorVehicle] = useState("");
  const [newDebtorSlip, setNewDebtorSlip] = useState("");
  const [customVehicle, setCustomVehicle] = useState(false);
  const [khandhareEntries, setKhandhareEntries] = useState<KhandharePetroleumRow[]>([]);
  const [newKpName, setNewKpName] = useState("");
  const [newKpVehicleNumber, setNewKpVehicleNumber] = useState("");
  const [newKpSlipNumber, setNewKpSlipNumber] = useState("");
  const [newKpAmount, setNewKpAmount] = useState("");

  // Cross-DSM QR Payments state
  const [showCrossQrSection, setShowCrossQrSection] = useState(false);
  const [dsmUsersList, setDsmUsersList] = useState<{ id: string; fullName: string }[]>([]);
  const [qrPayments, setQrPayments] = useState<DsmQrPaymentRow[]>([]);
  const [newQrTargetDsm, setNewQrTargetDsm] = useState("");
  const [newQrAmount, setNewQrAmount] = useState("");
  const [newQrTid, setNewQrTid] = useState("");
  const [newQrBatch, setNewQrBatch] = useState("");
  // Cash 1 Deposit Amount
  const [cash1Amount, setCash1Amount] = useState<number>(0);
  const [cash1Denom500, setCash1Denom500] = useState<number>(0);
  const [cash1Denom200, setCash1Denom200] = useState<number>(0);
  const [cash1Denom100, setCash1Denom100] = useState<number>(0);

  // Cash 3 (Final Cash) state
  const [cash3Denom500, setCash3Denom500] = useState<number>(0);
  const [cash3Denom200, setCash3Denom200] = useState<number>(0);
  const [cash3Denom100, setCash3Denom100] = useState<number>(0);
  const [cash3Denom50, setCash3Denom50] = useState<number>(0);
  const [cash3Denom20, setCash3Denom20] = useState<number>(0);
  const [cash3Denom10, setCash3Denom10] = useState<number>(0);
  const [cash3Coins, setCash3Coins] = useState<number>(0);
  const cash3Amount =
    cash3Denom500 * 500 +
    cash3Denom200 * 200 +
    cash3Denom100 * 100 +
    cash3Denom50 * 50 +
    cash3Denom20 * 20 +
    cash3Denom10 * 10 +
    cash3Coins;

  // Debtor Repayments state
  const [debtorRepayments, setDebtorRepayments] = useState<DebtorRepaymentRow[]>([]);
  const [newRepaymentDebtor, setNewRepaymentDebtor] = useState<string>("");
  const [newRepaymentMode, setNewRepaymentMode] = useState<string>("Cash");
  const [newRepaymentAmount, setNewRepaymentAmount] = useState<string>("");
  const [newRepaymentNotes, setNewRepaymentNotes] = useState<string>("");

  const [others, setOthers] = useState(0);
  const [collectionReduction, setCollectionReduction] = useState<number>(0);
  const [collectionReductionRemark, setCollectionReductionRemark] = useState<string>("");
  const [expenseEntries, setExpenseEntries] = useState<ExpenseRow[]>([]);
  const [newExpenseDescription, setNewExpenseDescription] = useState("");
  const [newExpenseAmount, setNewExpenseAmount] = useState("");

  const expense = expenseEntries.reduce((sum, item) => sum + item.amount, 0);
  const expenseNotes = expenseEntries
    .map((item) => `${item.description} (₹${item.amount.toFixed(2)})`)
    .join(", ");

  // Slot-based collections fields
  const [phonePeMorning, setPhonePeMorning] = useState<number>(0);
  const [phonePeTidMorning, setPhonePeTidMorning] = useState<string>("");
  const [phonePeBatchMorning, setPhonePeBatchMorning] = useState<string>("");
  const [phonePeDay, setPhonePeDay] = useState<number>(0);
  const [phonePeTidDay, setPhonePeTidDay] = useState<string>("");
  const [phonePeBatchDay, setPhonePeBatchDay] = useState<string>("");
  const [phonePeNight, setPhonePeNight] = useState<number>(0);
  const [phonePeTidNight, setPhonePeTidNight] = useState<string>("");
  const [phonePeBatchNight, setPhonePeBatchNight] = useState<string>("");

  const [creditCardMorning, setCreditCardMorning] = useState<number>(0);
  const [creditCardTidMorning, setCreditCardTidMorning] = useState<string>("");
  const [creditCardBatchMorning, setCreditCardBatchMorning] =
    useState<string>("");
  const [creditCardDay, setCreditCardDay] = useState<number>(0);
  const [creditCardTidDay, setCreditCardTidDay] = useState<string>("");
  const [creditCardBatchDay, setCreditCardBatchDay] = useState<string>("");
  const [creditCardNight, setCreditCardNight] = useState<number>(0);
  const [creditCardTidNight, setCreditCardTidNight] = useState<string>("");
  const [creditCardBatchNight, setCreditCardBatchNight] = useState<string>("");

  const [petroCardMorning, setPetroCardMorning] = useState<number>(0);
  const [petroCardTidMorning, setPetroCardTidMorning] = useState<string>("");
  const [petroCardBatchMorning, setPetroCardBatchMorning] =
    useState<string>("");
  const [petroCardDay, setPetroCardDay] = useState<number>(0);
  const [petroCardTidDay, setPetroCardTidDay] = useState<string>("");
  const [petroCardBatchDay, setPetroCardBatchDay] = useState<string>("");
  const [petroCardNight, setPetroCardNight] = useState<number>(0);
  const [petroCardTidNight, setPetroCardTidNight] = useState<string>("");
  const [petroCardBatchNight, setPetroCardBatchNight] = useState<string>("");

  const [debtorEntries, setDebtorEntries] = useState<
    {
      debtorName: string;
      amount: number;
      vehicleNumber?: string;
      slipNumber?: string;
      time: string;
    }[]
  >([]);

  const [cardSwipeDetails, setCardSwipeDetails] = useState<
    { mode: string; amount: number; tid: string; batch: string; otp?: string }[]
  >([]);

  // Dynamic Station Configuration
  const [stationConfig, setStationConfig] = useState<StationConfig>(() => {
    const initialStation = (profile?.StationId || (profile as any)?.station_id || "").trim();
    if (typeof localStorage !== "undefined" && initialStation) {
      try {
        const cacheKey = `station_config_${initialStation.toLowerCase()}`;
        const cached = localStorage.getItem(cacheKey);
        if (cached) {
          const parsed = JSON.parse(cached);
          if (parsed && (parsed.stationId === initialStation || !parsed.stationId)) {
            return sanitizeCachedStationConfig(parsed, initialStation);
          }
        }
      } catch {}
    }
    return getDefaultStationConfig(initialStation);
  });

  useEffect(() => {
    const stId = (profile?.StationId || (profile as any)?.station_id || "").trim();
    if (stId) {
      fetchStationConfig(stId).then((cfg) => {
        setStationConfig(cfg);
      });
    }
  }, [profile?.StationId, (profile as any)?.station_id]);

  // Whenever stationConfig updates with authoritative rates, propagate to existing nozzle rows immediately
  useEffect(() => {
    if (!stationConfig || nozzleRows.length === 0) return;
    setNozzleRows((prevRows) => {
      const { rows, changed } = reconcileNozzleRowRates(prevRows, stationConfig);
      return changed ? rows : prevRows;
    });
  }, [stationConfig]);

  const cash1Enabled = Boolean(stationConfig?.features?.cash1Enabled ?? true);
  const cash2Enabled = Boolean(stationConfig?.features?.cash2Enabled ?? true);
  const cash1DenominationsEnabled = Boolean(
    stationConfig?.features?.cash1DenominationsEnabled ??
    stationConfig?.features?.cashDenominationsEnabled ??
    false
  );
  const cash2DenominationsEnabled = Boolean(stationConfig?.features?.cash2DenominationsEnabled ?? true);
  const debtorRepaymentEnabled = Boolean(stationConfig?.features?.debtorRepaymentEnabled ?? true);
  const collectionReductionEnabled = Boolean(stationConfig?.features?.collectionReductionEnabled ?? true);
  const otpMachineTrackingEnabled = Boolean(
    stationConfig?.features?.otpMachineTrackingEnabled ??
    (stationConfig?.features as any)?.otpMachineTracking
  );
  const multiTidTransactionsEnabled = Boolean(
    stationConfig?.features?.multiTidTransactionsEnabled ?? true
  );
  const cash3Enabled = Boolean(
    stationConfig?.features?.cash3Enabled ?? false
  );
  const splitMorningNightEnabled = Boolean(stationConfig?.features?.splitMorningNightEnabled);

  const cashDeposit = !cash1Enabled
    ? 0
    : cash1DenominationsEnabled
    ? (cash1Denom500 * 500 + cash1Denom200 * 200 + cash1Denom100 * 100)
    : cash1Amount;

  const cash = !cash2Enabled
    ? 0
    : cash2DenominationsEnabled
    ? (denom500 * 500 + denom200 * 200 + denom100 * 100)
    : cash2ScalarAmount;

  // Machine OTP Transactions & Dynamic Collections
  const [machineTransactions, setMachineTransactions] = useState<OtpTransactionItem[]>([]);
  const [newTxType, setNewTxType] = useState<string>("");
  const [newTxAmount, setNewTxAmount] = useState("");
  const [newTxOtp, setNewTxOtp] = useState("");
  const [newTxSlot, setNewTxSlot] = useState("General");
  const [newTxTid, setNewTxTid] = useState("");
  const [manualDynamicAmounts, setManualDynamicAmounts] = useState<Record<string, number>>({});
  const [dynamicValues, setDynamicValues] = useState<
    Record<string, { amount: number; tid: string; batch: string; otp?: string }>
  >({});

  const isPineLabsCode = (code: string) => {
    const clean = (code || "").toUpperCase().replace(/_/g, "").replace(/\s+/g, "");
    return clean === "PINELABSCARD" || clean === "PINELABCARD" || clean === "PINELABS" || clean === "CREDITCARD" || clean === "CREDITDEBITCARD";
  };

  const pineLabsConfig = useMemo(() => {
    if (!stationConfig?.collectionTypes) return null;
    return stationConfig.collectionTypes.find((c) => isPineLabsCode(c.code)) || null;
  }, [stationConfig?.collectionTypes]);

  const isPineLabsTidEnabled = pineLabsConfig ? Boolean(pineLabsConfig.hasTidBatch) : true;
  const isPineLabsActive = pineLabsConfig ? pineLabsConfig.isActive !== false : (isTypeActive("CREDIT_CARD") || isTypeActive("PINELABS_CARD"));
  const pineLabsDisplayName = pineLabsConfig?.displayName || "Pine Labs Card";

  const phonePeConfig = useMemo(() => {
    if (!stationConfig?.collectionTypes) return null;
    return stationConfig.collectionTypes.find((c) => c.code.toUpperCase() === "PHONEPE") || null;
  }, [stationConfig?.collectionTypes]);

  const { isPhonePeTidVisible, isPhonePeBatchVisible, phonePeGridColumns } = useMemo(() => {
    return resolvePhonePeVisibility(stationConfig?.features, phonePeConfig);
  }, [stationConfig?.features, phonePeConfig]);

  // Configuration-driven Manual-only eligibility:
  // Active dynamic types without TID/OTP, OR active card/digital types when multi-TID tracking is disabled
  const manualOnlyTypes = useMemo(() => {
    const list: { code: string; displayName: string }[] = [];
    const seenCodes = new Set<string>();
    if (stationConfig?.collectionTypes) {
      for (const ct of stationConfig.collectionTypes) {
        if (ct.isActive === false) continue;
        const clean = ct.code.toUpperCase().replace(/_/g, "");
        if (clean === "PETROCARD" || clean === "PHONEPE" || clean === "CASHDEPOSIT") continue;

        if (isPineLabsCode(ct.code)) {
          if (!isTidEligibleType(ct)) {
            const aliasKey = "PINELABS_CARD_ALIAS";
            if (!seenCodes.has(aliasKey)) {
              seenCodes.add(aliasKey);
              list.push({ code: ct.code, displayName: ct.displayName || "Pine Labs Card" });
            }
          }
          continue;
        }

        if (isManualOnlyType(ct) || !multiTidTransactionsEnabled) {
          if (!seenCodes.has(ct.code.toUpperCase())) {
            seenCodes.add(ct.code.toUpperCase());
            list.push({ code: ct.code, displayName: ct.displayName || ct.code });
          }
        }
      }
    }
    return list;
  }, [stationConfig?.collectionTypes, multiTidTransactionsEnabled]);

  // Configuration-driven eligibility for TID and/or OTP
  const isTidOrOtpEnabledForType = (code: string) => {
    const isPine = isPineLabsCode(code);
    const ct = (stationConfig?.collectionTypes || []).find((c) =>
      isPine ? isPineLabsCode(c.code) : c.code.toUpperCase() === code.toUpperCase()
    );
    if (!ct) return true; // Default built-ins (PETROCARD, CREDIT_CARD, PHONEPE) default to TID/OTP enabled
    return isTidEligibleType(ct) || isOtpEligibleType(ct);
  };

  // Shared configuration-driven eligibility:
  // Strictly filter OTP dropdown by developer settings: ct.hasOtp === true, strictly excluding manual-only
  const eligibleOtpTypes = useMemo(() => {
    const list: { code: string; displayName: string }[] = [];
    const seen = new Set<string>();
    if (otpMachineTrackingEnabled && stationConfig?.collectionTypes) {
      for (const ct of stationConfig.collectionTypes) {
        if (isOtpEligibleType(ct) && !isManualOnlyType(ct) && ct.isActive !== false) {
          const isPine = isPineLabsCode(ct.code);
          const dedupeKey = isPine ? "PINELABS_CARD_ALIAS" : ct.code.toUpperCase();
          if (!seen.has(dedupeKey)) {
            seen.add(dedupeKey);
            list.push({ code: ct.code, displayName: isPine ? (ct.displayName || "Pine Labs Card") : (ct.displayName || ct.code) });
          }
        }
      }
    }
    return list;
  }, [stationConfig?.collectionTypes, otpMachineTrackingEnabled]);

  // Itemized Manual TID Transactions
  const [manualTidTransactions, setManualTidTransactions] = useState<ManualTidTransactionItem[]>([]);
  const [newManualTidType, setNewManualTidType] = useState<string>("");
  const [newManualTidAmount, setNewManualTidAmount] = useState("");
  const [newManualTid, setNewManualTid] = useState("");
  const [newManualBatch, setNewManualBatch] = useState("");
  const [newManualSlot, setNewManualSlot] = useState("General");
  const [isCustomTid, setIsCustomTid] = useState(false);

  // Configuration-driven TID eligibility: HasTidBatch = true, strictly excluding manual-only
  const eligibleTidTypes = useMemo(() => {
    const list: { code: string; displayName: string }[] = [];
    const seen = new Set<string>();
    if (stationConfig?.collectionTypes) {
      for (const ct of stationConfig.collectionTypes) {
        if (isTidEligibleType(ct) && !isManualOnlyType(ct) && ct.isActive !== false) {
          const isPine = isPineLabsCode(ct.code);
          const dedupeKey = isPine ? "PINELABS_CARD_ALIAS" : ct.code.toUpperCase();
          if (!seen.has(dedupeKey)) {
            seen.add(dedupeKey);
            list.push({ code: ct.code, displayName: isPine ? (ct.displayName || "Pine Labs Card") : (ct.displayName || ct.code) });
          }
        }
      }
    }
    return list;
  }, [stationConfig?.collectionTypes]);

  // Dynamically aggregate unique station TIDs for fast dropdown selection
  const availableStationTids = useMemo(() => {
    const set = new Set<string>();
    [
      phonePeTidMorning, phonePeTidDay, phonePeTidNight,
      creditCardTidMorning, creditCardTidDay, creditCardTidNight,
      petroCardTidMorning, petroCardTidDay, petroCardTidNight,
    ].forEach((t) => { if (t && t.trim()) set.add(t.trim()); });

    Object.values(dynamicValues).forEach((v) => {
      if (v?.tid && v.tid.trim()) set.add(v.tid.trim());
    });

    machineTransactions.forEach((m) => {
      if (m.tid && m.tid.trim()) set.add(m.tid.trim());
    });

    manualTidTransactions.forEach((m) => {
      if (m.tid && m.tid.trim()) set.add(m.tid.trim());
    });

    return Array.from(set).filter(Boolean);
  }, [
    phonePeTidMorning, phonePeTidDay, phonePeTidNight,
    creditCardTidMorning, creditCardTidDay, creditCardTidNight,
    petroCardTidMorning, petroCardTidDay, petroCardTidNight,
    dynamicValues, machineTransactions, manualTidTransactions
  ]);

  const getManualTidTotalForType = (code: string) =>
    manualTidTransactions
      .filter((t) => t.collectionTypeCode.toUpperCase() === code.toUpperCase())
      .reduce((sum, t) => sum + (t.amount || 0), 0);

  const addManualTidTransaction = () => {
    const amt = parseFloat(newManualTidAmount);
    if (!amt || amt <= 0) return;
    const targetCode = newManualTidType || (eligibleTidTypes.length > 0 ? eligibleTidTypes[0].code : "");
    if (!targetCode) return;
    const effectiveSlot = newManualSlot || (shiftType === "B" ? "Day" : "Morning");
    const newTx: ManualTidTransactionItem = {
      id: typeof crypto !== "undefined" && crypto.randomUUID ? crypto.randomUUID() : (Math.random().toString(36).substring(2, 9) + Date.now().toString(36)),
      collectionTypeCode: targetCode.toUpperCase(),
      amount: amt,
      tid: newManualTid.trim(),
      batch: newManualBatch.trim(),
      slot: effectiveSlot,
    };
    setManualTidTransactions((prev) => [...prev, newTx]);
    setNewManualTidAmount("");
    setNewManualTid("");
    setNewManualBatch("");
    setIsCustomTid(false);
  };

  const removeManualTidTransaction = (id: string) => {
    setManualTidTransactions((prev) => prev.filter((t) => t.id !== id));
  };

  const personalLedgerName = stationConfig.features.personalLedgerName || "Personal Ledger";

  const getTransactionsForType = (code: string) =>
    machineTransactions.filter(
      (t) => t.collectionTypeCode.toUpperCase() === code.toUpperCase()
    );

  const getMachineTotalForType = (code: string) =>
    getTransactionsForType(code).reduce((sum, t) => sum + (t.amount || 0), 0);

  // Live aggregate totals (TID + OTP) for collection types that have TID or OTP enabled
  const collectionTypeTotals = useMemo(() => {
    const list: { code: string; displayName: string; tidAmount: number; otpAmount: number; total: number }[] = [];
    const seen = new Set<string>();

    const allCandidateCodes = [
      ...eligibleTidTypes.map((t) => t.code),
      ...eligibleOtpTypes.map((t) => t.code),
      ...manualTidTransactions.map((t) => t.collectionTypeCode),
      ...machineTransactions.map((t) => t.collectionTypeCode),
    ];

    allCandidateCodes.forEach((rawCode) => {
      const code = rawCode.toUpperCase();
      if (seen.has(code)) return;
      seen.add(code);
      const ct = (stationConfig?.collectionTypes || []).find((c) => c.code.toUpperCase() === code);
      const displayName = ct?.displayName || (code === "PHONEPE" ? "PhonePe" : code === "CREDIT_CARD" ? "Credit / Debit Card" : code === "PETROCARD" ? "PetroCard" : code.replace(/_/g, " "));
      const tidAmount = getManualTidTotalForType(code);
      const otpAmount = getMachineTotalForType(code);
      const total = tidAmount + otpAmount;
      if (total > 0) {
        list.push({ code, displayName, tidAmount, otpAmount, total });
      }
    });

    return list;
  }, [eligibleTidTypes, eligibleOtpTypes, manualTidTransactions, machineTransactions, stationConfig?.collectionTypes]);

  // Per-collection-type Manual Entry Toggles & Slot Enforcement
  const [manualEntryToggles, setManualEntryToggles] = useState<Record<string, boolean>>({});

  function isManualEnabled(typeCode: string): boolean {
    const clean = (typeCode || "").toUpperCase().replace(/_/g, "").replace(/\s+/g, "");
    if (manualEntryToggles[clean] !== undefined) {
      return manualEntryToggles[clean];
    }
    // Manual entry is enabled by default, even when OTP machine tracking has transactions
    return true;
  }

  function toggleManualEnabled(typeCode: string, enabled: boolean) {
    const clean = (typeCode || "").toUpperCase().replace(/_/g, "").replace(/\s+/g, "");
    setManualEntryToggles((prev) => ({ ...prev, [clean]: enabled }));
  }

  function isTypeActive(typeCode: string): boolean {
    if (!stationConfig?.collectionTypes) return true;
    const isPine = isPineLabsCode(typeCode);
    const ct = stationConfig.collectionTypes.find((c) =>
      isPine ? isPineLabsCode(c.code) : c.code.toUpperCase().replace(/_/g, "").replace(/\s+/g, "") === (typeCode || "").toUpperCase().replace(/_/g, "").replace(/\s+/g, "")
    );
    if (!ct) return false;
    return ct.isActive !== false;
  }

  function getTypeSlotConfig(code: string) {
    const isPine = isPineLabsCode(code);
    const conf = stationConfig?.collectionTypes?.find((c) =>
      isPine ? isPineLabsCode(c.code) : c.code.toUpperCase().replace(/_/g, "").replace(/\s+/g, "") === (code || "").toUpperCase().replace(/_/g, "").replace(/\s+/g, "")
    );
    if (!conf) {
      return { enableMorning: true, enableDay: true, enableNight: true };
    }
    return {
      enableMorning: conf.enableMorning !== false,
      enableDay: conf.enableDay !== false,
      enableNight: conf.enableNight !== false,
    };
  }

  function isSplitEnabledForType(code: string): boolean {
    if (!splitMorningNightEnabled || shiftType === "B") return false;
    const sc = getTypeSlotConfig(code);
    return sc.enableMorning !== false && sc.enableNight !== false;
  }

  const getSharedTidBatch = (typeCode: string, slot: string) => {
    const code = typeCode.toUpperCase();
    if (code === "PHONEPE") {
      if (shiftType === "B" || slot === "Day") return { tid: phonePeTidDay, batch: phonePeBatchDay };
      if (slot === "Night") return { tid: phonePeTidNight, batch: phonePeBatchNight };
      return { tid: phonePeTidMorning, batch: phonePeBatchMorning };
    }
    if (code === "CREDIT_CARD") {
      if (shiftType === "B" || slot === "Day") return { tid: creditCardTidDay, batch: creditCardBatchDay };
      if (slot === "Night") return { tid: creditCardTidNight, batch: creditCardBatchNight };
      return { tid: creditCardTidMorning, batch: creditCardBatchMorning };
    }
    if (code === "PETROCARD") {
      if (shiftType === "B" || slot === "Day") return { tid: petroCardTidDay, batch: petroCardBatchDay };
      if (slot === "Night") return { tid: petroCardTidNight, batch: petroCardBatchNight };
      return { tid: petroCardTidMorning, batch: petroCardBatchMorning };
    }
    const dyn = dynamicValues[typeCode] || { tid: "", batch: "" };
    return { tid: dyn.tid || "", batch: dyn.batch || "" };
  };

  const syncParentCollectionTotal = (_typeCode: string, _txs: OtpTransactionItem[]) => {
    // Machine OTP transactions are automatically aggregated into effective totals
    // via getMachineTotalForType and machineTransactions.
    // We intentionally do NOT overwrite manual entry states (phonePeMorning, dynamicValues, etc.)
    // so that manual amounts remain strictly what the attendant manually typed, preventing doubled totals.
  };

  const addMachineTransaction = (typeCode?: string) => {
    const targetCode = (typeCode || newTxType || eligibleOtpTypes[0]?.code || "").trim();
    if (!targetCode) {
      alert("Please select a collection method for the Slip Number transaction.");
      return;
    }
    const amt = parseFloat(newTxAmount);
    if (!amt || isNaN(amt) || amt <= 0) {
      alert("Please enter a valid amount greater than 0.");
      return;
    }
    const otp = newTxOtp.trim();
    if (!otp) {
      alert("Slip Number is required for machine transactions.");
      return;
    }
    const effectiveSlot = newTxSlot || (shiftType === "B" ? "Day" : "Morning");
    const { tid, batch } = getSharedTidBatch(targetCode, effectiveSlot);
    const newTx: OtpTransactionItem = {
      id: Math.random().toString(36).substring(2, 9),
      collectionTypeCode: targetCode.toUpperCase(),
      amount: amt,
      otp: otp,
      tid: newTxTid.trim() || tid || "",
      batch: batch || "",
      slot: effectiveSlot,
    };
    const updated = [...machineTransactions, newTx];
    setMachineTransactions(updated);
    syncParentCollectionTotal(targetCode, updated);
    setNewTxAmount("");
    setNewTxOtp("");
    setNewTxTid("");
  };

  const removeMachineTransaction = (id: string) => {
    const tx = machineTransactions.find((t) => t.id === id);
    const updated = machineTransactions.filter((t) => t.id !== id);
    setMachineTransactions(updated);
    if (tx) {
      syncParentCollectionTotal(tx.collectionTypeCode, updated);
    }
  };

  // Oil & DEF Product Sales State
  const [availableProducts, setAvailableProducts] = useState<any[]>([]);
  const [productStocks, setProductStocks] = useState<Record<number, number>>(
    {},
  );
  const [stockSyncing, setStockSyncing] = useState(false);
  const [salesQuantities, setSalesQuantities] = useState<
    Record<number, number>
  >({}); // productId -> quantity
  const lastProductSyncKeyRef = useRef<string | null>(null);

  // Loading state for nozzle config
  const [nozzleLoading, setNozzleLoading] = useState(true);
  const [nozzleError, setNozzleError] = useState("");

  // UI State
  const [step, setStep] = useState<"readings" | "collections" | "review">(
    "readings",
  );
  const [error, setError] = useState("");
  const [success, setSuccess] = useState(false);
  const [online, setOnline] = useState(navigator.onLine);
  const [validationErrors, setValidationErrors] = useState<string[]>([]);

  const profileStationId = (profile?.StationId || "").trim();
  const rawProfileStationId = ((profile as any)?.station_id || "").trim();
  const activeStationId = profileStationId || rawProfileStationId;
  const activePumpId = pumpId || (profile?.AssignedPump ?? 0);

  useEffect(() => {
    const syncKey = `${activeStationId}:${online ? "online" : "offline"}`;
    if (lastProductSyncKeyRef.current === syncKey) return;

    let cancelled = false;
    async function loadProductsAndStock() {
      const shouldSyncFromServer = Boolean(online && activeStationId);
      if (shouldSyncFromServer) {
        setStockSyncing(true);
      }
      try {
        const result = await refreshAndLoadShiftProductsAndStock(
          activeStationId,
          online,
        );
        if (cancelled) return;
        setAvailableProducts(result.products);
        setProductStocks(result.stockMap);
        lastProductSyncKeyRef.current = syncKey;
      } catch (err) {
        console.error(
          "Failed to refresh/load products and stock:",
          err,
        );
      } finally {
        if (!cancelled) {
          setStockSyncing(false);
        }
      }
    }
    loadProductsAndStock();

    return () => {
      cancelled = true;
    };
  }, [activeStationId, online]);

  const draftStorageKey = profile
    ? `dsm-shift-draft:${activeStationId}:${profile.AssignedDate}:${profile.AssignedPump}:${profile.AssignedShift}`
    : undefined;

  // Stable authenticated DSM identifier: profile.id (SyncGuid) or profile.AuthUserId (UUID), NEVER FullName alone (Safeguard 1)
  const stableDsmId = (profile?.id || profile?.AuthUserId || "").trim();

  const collectionsStorageKey = useMemo(() => {
    return buildShiftCollectionsKey(
      activeStationId,
      stableDsmId,
      shiftDate,
      shiftType,
      activePumpId
    );
  }, [activeStationId, stableDsmId, shiftDate, shiftType, activePumpId]);

  const [storageWarning, setStorageWarning] = useState<string | null>(null);
  const [showClearDraftModal, setShowClearDraftModal] = useState(false);
  const [isClearingDraft, setIsClearingDraft] = useState(false);
  const [clearDraftNotice, setClearDraftNotice] = useState<string | null>(null);
  const isClearingRef = useRef(false);
  const collectionsHydratedRef = useRef(false);
  const activeCollectionsKeyRef = useRef<string | null>(null);
  const collectionsReadCounterRef = useRef(0);
  const latestSavedVersionRef = useRef(0);

  const handleConfirmClearCollections = async () => {
    if (!collectionsStorageKey) {
      setShowClearDraftModal(false);
      return;
    }
    setIsClearingDraft(true);
    setClearDraftNotice(null);
    try {
      isClearingRef.current = true;
      await clearShiftCollectionsDraft(collectionsStorageKey);
      setDebtorEntries([]);
      setMachineTransactions([]);
      latestSavedVersionRef.current++;
      setShowClearDraftModal(false);
      setClearDraftNotice("Local debtor and OTP draft entries cleared.");
      setTimeout(() => setClearDraftNotice(null), 4000);
    } catch (err: any) {
      console.error("Failed to clear local collections draft:", err);
      setStorageWarning("Warning: Failed to clear local collections draft from browser storage.");
    } finally {
      isClearingRef.current = false;
      setIsClearingDraft(false);
    }
  };

  useEffect(() => {
    const on = () => setOnline(true);
    const off = () => setOnline(false);
    window.addEventListener("online", on);
    window.addEventListener("offline", off);
    return () => {
      window.removeEventListener("online", on);
      window.removeEventListener("offline", off);
    };
  }, []);

  const draftRestoredRef = useRef(false);
  useEffect(() => {
    if (!profile || !draftStorageKey || draftRestoredRef.current) return;
    draftRestoredRef.current = true;
    const saved = localStorage.getItem(draftStorageKey);
    if (!saved) return;

    try {
      const parsed = JSON.parse(saved);
      if (parsed.shiftDate) setShiftDate(parsed.shiftDate);
      if (parsed.notes) setNotes(parsed.notes);
      setDenom500(parsed.denom500 ?? 0);
      setDenom200(parsed.denom200 ?? 0);
      setDenom100(parsed.denom100 ?? 0);
      setDenom50(parsed.denom50 ?? 0);
      setDenom20(parsed.denom20 ?? 0);
      setDenom10(parsed.denom10 ?? 0);
      setCoins(parsed.coins ?? 0);
      setCash1Amount(parsed.cash1Amount ?? 0);
      setCash1Denom500(parsed.cash1Denom500 ?? 0);
      setCash1Denom200(parsed.cash1Denom200 ?? 0);
      setCash1Denom100(parsed.cash1Denom100 ?? 0);

      setNewDebtorName(parsed.newDebtorName ?? "");
      setNewDebtorAmount(parsed.newDebtorAmount ?? "");
      setNewDebtorVehicle(parsed.newDebtorVehicle ?? "");
      setNewDebtorSlip(parsed.newDebtorSlip ?? "");
      setCustomVehicle(parsed.customVehicle ?? false);
      setOthers(parsed.others ?? 0);
      setCollectionReduction(parsed.collectionReduction ?? 0);
      setCollectionReductionRemark(parsed.collectionReductionRemark ?? "");
      if (parsed.expenseEntries && Array.isArray(parsed.expenseEntries)) {
        setExpenseEntries(parsed.expenseEntries);
      } else if (parsed.expense && parsed.expense > 0) {
        setExpenseEntries([
          { description: parsed.expenseNotes || "Expense", amount: parsed.expense },
        ]);
      } else {
        setExpenseEntries([]);
      }
      setPhonePeMorning(parsed.phonePeMorning ?? 0);
      setPhonePeTidMorning(parsed.phonePeTidMorning ?? "");
      setPhonePeBatchMorning(parsed.phonePeBatchMorning ?? "");
      setPhonePeDay(parsed.phonePeDay ?? 0);
      setPhonePeTidDay(parsed.phonePeTidDay ?? "");
      setPhonePeBatchDay(parsed.phonePeBatchDay ?? "");
      setPhonePeNight(parsed.phonePeNight ?? 0);
      setPhonePeTidNight(parsed.phonePeTidNight ?? "");
      setPhonePeBatchNight(parsed.phonePeBatchNight ?? "");
      setCreditCardMorning(parsed.creditCardMorning ?? 0);
      setCreditCardTidMorning(parsed.creditCardTidMorning ?? "");
      setCreditCardBatchMorning(parsed.creditCardBatchMorning ?? "");
      setCreditCardDay(parsed.creditCardDay ?? 0);
      setCreditCardTidDay(parsed.creditCardTidDay ?? "");
      setCreditCardBatchDay(parsed.creditCardBatchDay ?? "");
      setCreditCardNight(parsed.creditCardNight ?? 0);
      setCreditCardTidNight(parsed.creditCardTidNight ?? "");
      setCreditCardBatchNight(parsed.creditCardBatchNight ?? "");
      setPetroCardMorning(parsed.petroCardMorning ?? 0);
      setPetroCardTidMorning(parsed.petroCardTidMorning ?? "");
      setPetroCardBatchMorning(parsed.petroCardBatchMorning ?? "");
      setPetroCardDay(parsed.petroCardDay ?? 0);
      setPetroCardTidDay(parsed.petroCardTidDay ?? "");
      setPetroCardBatchDay(parsed.petroCardBatchDay ?? "");
      setPetroCardNight(parsed.petroCardNight ?? 0);
      setPetroCardTidNight(parsed.petroCardTidNight ?? "");
      setPetroCardBatchNight(parsed.petroCardBatchNight ?? "");
      if (parsed.debtorEntries && Array.isArray(parsed.debtorEntries) && parsed.debtorEntries.length > 0) {
        setDebtorEntries(parsed.debtorEntries);
      }
      setCardSwipeDetails(parsed.cardSwipeDetails ?? []);
      setSalesQuantities(parsed.salesQuantities ?? {});
      setKhandhareEntries(parsed.khandhareEntries ?? []);
      setQrPayments(parsed.qrPayments ?? []);
      const restoredManualAmounts: Record<string, number> = { ...(parsed.manualDynamicAmounts || {}) };
      const rawMachine = parsed.machineTransactions || [];
      const cleanMachine = rawMachine.filter((m: any) => {
        const mCode = m.collectionTypeCode?.toUpperCase();
        const ct = (stationConfig?.collectionTypes || []).find((c) => c.code.toUpperCase() === mCode);
        return !ct || !isManualOnlyType(ct);
      });
      if (cleanMachine && cleanMachine.length > 0) {
        setMachineTransactions(cleanMachine);
      }

      const rawTids: ManualTidTransactionItem[] = parsed.manualTidTransactions ? [...parsed.manualTidTransactions] : [];
      const cleanedTids: ManualTidTransactionItem[] = [];

      rawTids.forEach((t) => {
        const tCode = t.collectionTypeCode.toUpperCase();
        const ct = (stationConfig?.collectionTypes || []).find((c) => c.code.toUpperCase() === tCode);
        const isManual = (t.id && t.id.startsWith("manual-scalar-")) || (ct && isManualOnlyType(ct));
        if (isManual) {
          if (!restoredManualAmounts[tCode] && t.amount > 0) {
            restoredManualAmounts[tCode] = t.amount;
          }
        } else {
          cleanedTids.push(t);
        }
      });

      if (parsed.dynamicValues) {
        Object.entries(parsed.dynamicValues).forEach(([code, val]: [string, any]) => {
          const amt = Number(val?.amount) || 0;
          if (amt > 0) {
            const uCode = code.toUpperCase();
            const ct = (stationConfig?.collectionTypes || []).find((c) => c.code.toUpperCase() === uCode);
            if (ct && isManualOnlyType(ct)) {
              if (!restoredManualAmounts[uCode]) {
                restoredManualAmounts[uCode] = amt;
              }
            } else {
              const hasTid = cleanedTids.some((t) => t.collectionTypeCode.toUpperCase() === uCode);
              const hasOtp = cleanMachine.some((m: any) => m.collectionTypeCode?.toUpperCase() === uCode);
              if (!hasTid && !hasOtp) {
                cleanedTids.push({
                  id: `legacy-${code}-${Date.now()}`,
                  collectionTypeCode: code,
                  amount: amt,
                  tid: val?.tid || "",
                  batch: val?.batch || "",
                  slot: val?.slot || (parsed.shiftType === "B" ? "Day" : "Morning"),
                });
              }
            }
          }
        });
      }

      setManualDynamicAmounts(restoredManualAmounts);
      setManualTidTransactions(cleanedTids);
      setDynamicValues({});
      if (parsed.qrPayments && parsed.qrPayments.length > 0) {
        setShowCrossQrSection(true);
      }
      setStep(parsed.step ?? "readings");
      if (parsed.nozzleRows && Array.isArray(parsed.nozzleRows)) {
        const uniqueNozzleRows: any[] = [];
        const seenIds = new Set<number>();
        parsed.nozzleRows.forEach((row: any) => {
          if (row.nozzleId && !seenIds.has(row.nozzleId)) {
            seenIds.add(row.nozzleId);
            // Authoritative station-specific rate must override stale draft rates
            const res = validateNozzleRateResolution(stationConfig, row.fuelType, row.tankName);
            uniqueNozzleRows.push({
              ...row,
              rowId: uniqueNozzleRows.length + 1,
              rate: res.rate > 0 ? res.rate : 0,
              rateError: res.error,
            });
          }
        });
        setNozzleRows(uniqueNozzleRows);
      }
    } catch (err) {
      console.error("Failed to restore draft:", err);
    }
  }, [profile, draftStorageKey]);

  // ── IndexedDB Shift Collections Persistence (Debtor entries & Machine OTP transactions) ──

  // 1. Asynchronously restore debtor and OTP collections from isolated IndexedDB
  useEffect(() => {
    activeCollectionsKeyRef.current = collectionsStorageKey;

    if (!collectionsStorageKey) {
      collectionsHydratedRef.current = false;
      return;
    }

    const targetKey = collectionsStorageKey;
    const readId = ++collectionsReadCounterRef.current;
    collectionsHydratedRef.current = false;

    getShiftCollectionsDraft(targetKey)
      .then((savedDraft) => {
        // Protect against stale hydration if key changed while read was pending (Safeguard 5)
        if (activeCollectionsKeyRef.current !== targetKey || collectionsReadCounterRef.current !== readId) {
          return;
        }

        if (savedDraft) {
          if (Array.isArray(savedDraft.debtorEntries)) {
            setDebtorEntries(savedDraft.debtorEntries);
          }
          if (Array.isArray(savedDraft.machineTransactions)) {
            setMachineTransactions(savedDraft.machineTransactions);
          }
          latestSavedVersionRef.current = typeof savedDraft.version === "number" ? savedDraft.version : 0;
        }

        collectionsHydratedRef.current = true;
        setStorageWarning(null);
      })
      .catch((err) => {
        if (activeCollectionsKeyRef.current !== targetKey || collectionsReadCounterRef.current !== readId) {
          return;
        }
        console.error("Failed to load shift collections from IndexedDB:", err);
        collectionsHydratedRef.current = true;
        setStorageWarning("Warning: Could not read local debtor/OTP draft from browser storage.");
      });
  }, [collectionsStorageKey]);

  // 2. Persist debtor entries and machine OTP transactions to isolated IndexedDB
  useEffect(() => {
    // CRITICAL: Prevent hydration or in-progress clearing from overwriting stored data or resurrecting cleared drafts
    if (!collectionsHydratedRef.current || !collectionsStorageKey || isClearingRef.current) {
      return;
    }

    const hasDebtors = debtorEntries.length > 0;
    const hasMachine = machineTransactions.length > 0;
    if (!hasDebtors && !hasMachine) {
      return;
    }

    const versionToSave = ++latestSavedVersionRef.current;
    const draftRecord: ShiftCollectionsDraft = {
      key: collectionsStorageKey,
      stationId: activeStationId,
      dsmId: stableDsmId,
      shiftDate,
      shiftType,
      pumpId: activePumpId,
      debtorEntries,
      machineTransactions,
      version: versionToSave,
      updatedAt: new Date().toISOString(),
    };

    saveShiftCollectionsDraft(draftRecord)
      .then(() => {
        setStorageWarning(null);
      })
      .catch((err) => {
        console.error("Failed to persist shift collections to IndexedDB:", err);
        setStorageWarning("Warning: Failed to save debtor / OTP entries locally. Browser storage may be full or disabled.");
      });
  }, [collectionsStorageKey, activeStationId, stableDsmId, shiftDate, shiftType, activePumpId, debtorEntries, machineTransactions]);

  useEffect(() => {
    if (!profile || !draftStorageKey) return;

    const draftState = {
      shiftDate,
      notes,
      denom500,
      denom200,
      denom100,
      denom50,
      denom20,
      denom10,
      coins,
      cash1Amount,
      cash1Denom500,
      cash1Denom200,
      cash1Denom100,

      newDebtorName,
      newDebtorAmount,
      newDebtorVehicle,
      newDebtorSlip,
      customVehicle,
      others,
      collectionReduction,
      collectionReductionRemark,
      expenseEntries,
      newExpenseDescription,
      newExpenseAmount,
      expense,
      expenseNotes,
      phonePeMorning,
      phonePeTidMorning,
      phonePeBatchMorning,
      phonePeDay,
      phonePeTidDay,
      phonePeBatchDay,
      phonePeNight,
      phonePeTidNight,
      phonePeBatchNight,
      creditCardMorning,
      creditCardTidMorning,
      creditCardBatchMorning,
      creditCardDay,
      creditCardTidDay,
      creditCardBatchDay,
      creditCardNight,
      creditCardTidNight,
      creditCardBatchNight,
      petroCardMorning,
      petroCardTidMorning,
      petroCardBatchMorning,
      petroCardDay,
      petroCardTidDay,
      petroCardBatchDay,
      petroCardNight,
      petroCardTidNight,
      petroCardBatchNight,
      debtorEntries,
      cardSwipeDetails,
      salesQuantities,
      khandhareEntries,
      qrPayments,
      machineTransactions,
      manualTidTransactions: manualTidTransactions.filter((tx) => {
        const ct = (stationConfig?.collectionTypes || []).find((c) => c.code.toUpperCase() === tx.collectionTypeCode.toUpperCase());
        return !ct || !isManualOnlyType(ct);
      }),
      manualDynamicAmounts,
      dynamicValues,
      step,
      nozzleRows,
    };

    try {
      localStorage.setItem(draftStorageKey, JSON.stringify(draftState));
    } catch (err) {
      console.error("Failed to persist draft:", err);
    }
  }, [
    draftStorageKey,
    profile,
    shiftDate,
    notes,
    denom500,
    denom200,
    denom100,
    denom50,
    denom20,
    denom10,
    coins,
    cash1Denom500,
    cash1Denom200,
    cash1Denom100,

    newDebtorName,
    newDebtorAmount,
    newDebtorVehicle,
    newDebtorSlip,
    customVehicle,
    others,
    expense,
    expenseNotes,
    phonePeMorning,
    phonePeTidMorning,
    phonePeBatchMorning,
    phonePeDay,
    phonePeTidDay,
    phonePeBatchDay,
    phonePeNight,
    phonePeTidNight,
    phonePeBatchNight,
    creditCardMorning,
    creditCardTidMorning,
    creditCardBatchMorning,
    creditCardDay,
    creditCardTidDay,
    creditCardBatchDay,
    creditCardNight,
    creditCardTidNight,
    creditCardBatchNight,
    petroCardMorning,
    petroCardTidMorning,
    petroCardBatchMorning,
    petroCardDay,
    petroCardTidDay,
    petroCardBatchDay,
    petroCardNight,
    petroCardTidNight,
    petroCardBatchNight,
    debtorEntries,
    cardSwipeDetails,
    salesQuantities,
    khandhareEntries,
    qrPayments,
    machineTransactions,
    manualTidTransactions,
    manualDynamicAmounts,
    dynamicValues,
    step,
    nozzleRows,
  ]);

  useEffect(() => {
    if (success && profile && draftStorageKey) {
      localStorage.removeItem(draftStorageKey);
    }
  }, [success, profile, draftStorageKey]);

  // Load Creditors & Vehicles
  useEffect(() => {
    async function loadCreditors() {
      if (!profile) return;

      const cachedCreds = localStorage.getItem("cached_creditors");
      const cachedVehs = localStorage.getItem("cached_vehicles");
      if (cachedCreds) {
        setCreditorList(JSON.parse(cachedCreds));
      }
      if (cachedVehs) {
        setVehicleList(JSON.parse(cachedVehs));
      }

      if (!navigator.onLine) return;

      try {
        const { data: creds, error: credsErr } = await supabase
          .from("Creditors")
          .select("SyncGuid, Name")
          .eq("station_id", profile.StationId)
          .eq("IsActive", true)
          .order("Name", { ascending: true });

        if (!credsErr && creds) {
          const formattedCreds = creds.map((c) => ({
            id: c.SyncGuid,
            name: c.Name,
          }));
          setCreditorList(formattedCreds);
          localStorage.setItem(
            "cached_creditors",
            JSON.stringify(formattedCreds),
          );
        }

        const { data: vehs, error: vehsErr } = await supabase
          .from("DebtorVehicles")
          .select("CreditorId, VehicleNumber")
          .eq("station_id", profile.StationId)
          .eq("IsActive", true);

        if (!vehsErr && vehs) {
          const formattedVehs = vehs.map((v) => ({
            creditorId: v.CreditorId,
            vehicleNumber: v.VehicleNumber,
          }));
          setVehicleList(formattedVehs);
          localStorage.setItem(
            "cached_vehicles",
            JSON.stringify(formattedVehs),
          );
        }

        // Load DSM Users for Cross-DSM QR dropdown strictly for THIS station
        let formattedUsers: { id: string; fullName: string }[] = [];
        const stationId = (profile.StationId || "").trim();
        const cacheKey = `cached_dsm_users_${stationId}`;

        if (stationId) {
          try {
            // 1. Fetch from DsmUsers matching THIS station ID
            const { data: dsmUsers, error: dsmErr } = await supabase
              .from("DsmUsers")
              .select("SyncGuid, FullName, station_id, IsActive")
              .eq("station_id", stationId)
              .eq("IsActive", true)
              .order("FullName");

            if (!dsmErr && dsmUsers && dsmUsers.length > 0) {
              const userMap = new Map<string, string>();
              for (const u of dsmUsers) {
                if (u.FullName && u.FullName.trim()) {
                  userMap.set(u.FullName.trim(), u.SyncGuid || u.FullName.trim());
                }
              }
              formattedUsers = Array.from(userMap.entries()).map(([fullName, id]) => ({
                id,
                fullName,
              }));
            }
          } catch (err) {
            console.warn("Could not load from DsmUsers table:", err);
          }

          // 2. Fallback: Check DsmProfiles strictly for THIS station ID
          if (formattedUsers.length === 0) {
            try {
              const { data: profiles } = await supabase
                .from("DsmProfiles")
                .select("DsmName, station_id")
                .eq("station_id", stationId)
                .order("DsmName");

              if (profiles && profiles.length > 0) {
                const nameSet = new Set<string>();
                for (const p of profiles) {
                  if (p.DsmName && p.DsmName.trim()) {
                    nameSet.add(p.DsmName.trim());
                  }
                }
                formattedUsers = Array.from(nameSet).map((name) => ({
                  id: name,
                  fullName: name,
                }));
              }
            } catch (profErr) {
              console.warn("Could not load from DsmProfiles:", profErr);
            }
          }

          // 3. Fallback: Check DsmPumpAssignments for active DSMs at THIS station
          if (formattedUsers.length === 0) {
            try {
              const { data: assignments } = await supabase
                .from("DsmPumpAssignments")
                .select("DsmUsers(FullName, SyncGuid), station_id")
                .eq("station_id", stationId);

              if (assignments && assignments.length > 0) {
                const nameSet = new Map<string, string>();
                for (const a of assignments as any[]) {
                  const name = a.DsmUsers?.FullName;
                  const guid = a.DsmUsers?.SyncGuid || name;
                  if (name && name.trim()) {
                    nameSet.set(name.trim(), guid);
                  }
                }
                formattedUsers = Array.from(nameSet.entries()).map(([fullName, id]) => ({
                  id,
                  fullName,
                }));
              }
            } catch (assignErr) {
              console.warn("Could not load from DsmPumpAssignments:", assignErr);
            }
          }
        }

        if (formattedUsers.length > 0) {
          formattedUsers.sort((a, b) => a.fullName.localeCompare(b.fullName));
          setDsmUsersList(formattedUsers);
          localStorage.setItem(cacheKey, JSON.stringify(formattedUsers));
        } else {
          const cached = localStorage.getItem(cacheKey);
          if (cached) {
            try {
              setDsmUsersList(JSON.parse(cached));
            } catch {}
          }
        }
      } catch (e) {
        console.error("Failed to load creditors/vehicles/DSM users from Supabase:", e);
      }
    }
    loadCreditors();
  }, [profile]);



  // ── Load nozzle config from Supabase (set by manager) ───────
  const lastLoadedPumpRef = useRef<number | null>(null);
  async function loadNozzleConfig() {
    if (!profile || !pumpId) return;

    setNozzleLoading(true);
    setNozzleError("");

    try {
      const station = profile?.StationId ? profile.StationId.trim() : "";
      if (!station) {
        setNozzleLoading(false);
        return;
      }

      // 1. Fetch rates authoritatively from station configuration
      let latestConfig = stationConfig;
      if (station) {
        try {
          latestConfig = await fetchStationConfig(station);
          setStationConfig(latestConfig);
        } catch (e) {
          console.warn("Could not fetch fresh station config for nozzle rates:", e);
        }
      }

      let hsdRate = latestConfig.hsdRate || 0;
      let msIRate = latestConfig.msIRate || 0;
      let msIIRate = latestConfig.msIIRate || 0;
      let speedRate = latestConfig.speedRate || 0;
      let cngRate = latestConfig.cngRate || 0;

      // We load nozzles of both the primary and all connected pumps (deduplicated)
      const connectedPumps = Array.isArray(profile?.ConnectedPumps)
        ? profile.ConnectedPumps
        : (profile?.ConnectedPump ? [profile.ConnectedPump] : []);

      const pumpsToFetch = Array.from(
        new Set(
          [pumpId, ...connectedPumps].filter(
            (p): p is number => typeof p === "number" && p > 0,
          ),
        ),
      );

      // Try to fetch nozzle config from Supabase PumpMappings table
      let nozzleConfig: any[] | null = null;
      let nozzleErr: any = null;
      try {
        let pmQuery = supabase
          .from("PumpMappings")
          .select("NozzleNumber, FuelType, PumpId, TankName")
          .in("PumpId", pumpsToFetch)
          .eq("IsActive", true);

        if (station) {
          pmQuery = pmQuery.eq("station_id", station);
        }

        let pmRes = await pmQuery.order("NozzleNumber", { ascending: true });
        nozzleConfig = pmRes.data;
        nozzleErr = pmRes.error;

        // If no mappings returned and station was specified, retry case-insensitively
        if ((!nozzleConfig || nozzleConfig.length === 0) && station) {
          try {
            let retryPm = supabase
              .from("PumpMappings")
              .select("NozzleNumber, FuelType, PumpId, TankName")
              .in("PumpId", pumpsToFetch)
              .eq("IsActive", true);
            retryPm = typeof (retryPm as any).ilike === "function"
              ? (retryPm as any).ilike("station_id", station)
              : retryPm.eq("station_id", station.toLowerCase());
            const retryRes = await retryPm.order("NozzleNumber", { ascending: true });
            if (retryRes.data && retryRes.data.length > 0) {
              nozzleConfig = retryRes.data;
              nozzleErr = null;
            }
          } catch {}
        }

        if (nozzleErr) {
          let retryQuery = supabase
            .from("PumpMappings")
            .select("NozzleNumber, FuelType, PumpId")
            .in("PumpId", pumpsToFetch)
            .eq("IsActive", true);
          if (station) retryQuery = retryQuery.eq("station_id", station);
          const retryRes = await retryQuery.order("NozzleNumber", { ascending: true });
          if (!retryRes.error && retryRes.data) {
            nozzleConfig = retryRes.data;
            nozzleErr = null;
          }
        }
      } catch (pmEx) {
        console.error("Error querying PumpMappings:", pmEx);
      }

      let configRows: { nozzleId: number; fuelType: string; pumpId: number; tankName?: string }[] =
        [];
      let usedAuthoritativePumpMappings = false;

      if (!nozzleErr && nozzleConfig && nozzleConfig.length > 0) {
        usedAuthoritativePumpMappings = true;
        // Use Supabase config - deduplicate by NozzleNumber to prevent duplicate nozzle input cards
        const seenNozzles = new Set<number>();
        for (const r of nozzleConfig) {
          const nId = Number(r.NozzleNumber);
          if (nId && !seenNozzles.has(nId)) {
            seenNozzles.add(nId);
            configRows.push({
              nozzleId: nId,
              fuelType: r.FuelType,
              pumpId: r.PumpId,
              tankName: r.TankName || r.tank_name || "",
            });
          }
        }
      } else {
        const FALLBACK_CONFIG: Record<
          number,
          { nozzleId: number; fuelType: string; pumpId: number }[]
        > = {
          1: [
            { nozzleId: 1, fuelType: "MS-I", pumpId: 1 },
            { nozzleId: 3, fuelType: "HSD", pumpId: 1 },
          ],
          2: [
            { nozzleId: 2, fuelType: "MS-I", pumpId: 2 },
            { nozzleId: 4, fuelType: "HSD", pumpId: 2 },
          ],
          3: [
            { nozzleId: 5, fuelType: "MS-I", pumpId: 3 },
            { nozzleId: 7, fuelType: "HSD", pumpId: 3 },
          ],
          4: [
            { nozzleId: 6, fuelType: "MS-I", pumpId: 4 },
            { nozzleId: 8, fuelType: "HSD", pumpId: 4 },
          ],
          5: [
            { nozzleId: 9, fuelType: "MS-I", pumpId: 5 },
            { nozzleId: 11, fuelType: "HSD", pumpId: 5 },
          ],
          6: [
            { nozzleId: 10, fuelType: "MS-I", pumpId: 6 },
            { nozzleId: 12, fuelType: "HSD", pumpId: 6 },
          ],
        };

        const uniqueMap = new Map<
          number,
          { nozzleId: number; fuelType: string; pumpId: number }
        >();
        pumpsToFetch.forEach((pId) => {
          if (FALLBACK_CONFIG[pId]) {
            FALLBACK_CONFIG[pId].forEach((item) => {
              if (!uniqueMap.has(item.nozzleId)) {
                uniqueMap.set(item.nozzleId, item);
              }
            });
          }
        });
        configRows = Array.from(uniqueMap.values());
      }

      if (configRows.length === 0) {
        setNozzleError(
          `No nozzle configuration found for Pump ${pumpId}. Please contact your manager.`,
        );
        setNozzleRows([]);
        return;
      }

      const prevClosings: Record<number, number> = {};
      const nozzleRates: Record<number, number> = {};
      const nozzleFuelTypes: Record<number, string> = {};
      const nozzleIds = configRows.map((r) => r.nozzleId);

      // Purge legacy contaminated cache keys from older versions
      try {
        Object.keys(localStorage).forEach((k) => {
          if (k.startsWith("nozzle_openings_") && !k.startsWith("nozzle_openings_v2_")) {
            localStorage.removeItem(k);
          }
        });
      } catch {}

      const openingsCacheKey = (station && station.toLowerCase() !== "default")
        ? `nozzle_openings_v2_${station}`
        : "";
      let cachedOpenings: Record<number, number> = {};
      if (openingsCacheKey) {
        try {
          const cachedOpeningsStr = localStorage.getItem(openingsCacheKey);
          if (cachedOpeningsStr) {
            cachedOpenings = JSON.parse(cachedOpeningsStr);
          }
        } catch {}
      }

      let queriedSuccessfully = false;

      // ── Step 1: Most recent closing reading from NozzleReadings (Admin Side Ground Truth) ─
      // Query specifically per nozzle ordered by ClosingReading descending for the current station.
      // Since pump fuel meters strictly increase with each shift, the highest recorded closing reading
      // represents the latest authoritative ground truth from the admin side.
      try {
        await Promise.all(
          nozzleIds.map(async (nId) => {
            try {
              let readings: any[] | null = null;
              if (station) {
                const { data } = await supabase
                  .from("NozzleReadings")
                  .select("NozzleNumber, ClosingReading, OpeningReading, Rate, FuelType, NozzleReadingId, created_at, station_id")
                  .eq("NozzleNumber", nId)
                  .gt("ClosingReading", 0)
                  .eq("station_id", station)
                  .order("ClosingReading", { ascending: false, nullsFirst: false })
                  .limit(5);
                readings = data;
              }

              if (readings && readings.length > 0) {
                const bestEntry = readings.reduce((prev, curr) =>
                  Number(curr.ClosingReading) > Number(prev.ClosingReading) ? curr : prev
                );
                const val = Number(bestEntry.ClosingReading);
                if (val > 0) {
                  prevClosings[nId] = Math.max(val, prevClosings[nId] || 0);
                  if (bestEntry.FuelType) nozzleFuelTypes[nId] = bestEntry.FuelType;
                }
              }
            } catch (err) {
              console.error(`Failed to fetch latest NozzleReading for nozzle ${nId}:`, err);
            }
          })
        );
        queriedSuccessfully = true;
      } catch (e) {
        console.error("Failed to fetch latest NozzleReadings from admin side:", e);
      }

      // ── Step 2: DsmSubmissions for nozzles not yet in NozzleReadings or newer PWA submissions ───────────────
      try {
        if (station) {
          const { data: lastSubmissions } = await supabase
            .from("DsmSubmissions")
            .select("Id, ShiftDate, ShiftType, PumpId, SubmittedAt")
            .eq("StationId", station)
            .in("PumpId", pumpsToFetch)
            .in("Status", ["Approved", "Pending"])
            .order("ShiftDate", { ascending: false })
            .order("SubmittedAt", { ascending: false })
            .limit(10);

          if (lastSubmissions && lastSubmissions.length > 0) {
            for (const sub of lastSubmissions) {
              const { data: lastReadings } = await supabase
                .from("DsmSubmissionReadings")
                .select("NozzleId, ClosingReading, Rate, FuelType")
                .eq("SubmissionId", sub.Id);

              if (lastReadings && lastReadings.length > 0) {
                lastReadings.forEach((r: any) => {
                  const nId = Number(r.NozzleId);
                  const cVal = Number(r.ClosingReading);
                  if (cVal > 0) {
                    if (prevClosings[nId] === undefined || cVal > prevClosings[nId]) {
                      prevClosings[nId] = cVal;
                    }
                  }
                });
              }
            }
          }
        }
      } catch (e) {
        console.error("Failed to fetch from DsmSubmissions:", e);
      }

      // If offline / network error and no readings fetched, fallback to cachedOpenings
      if (!queriedSuccessfully) {
        nozzleIds.forEach((nId) => {
          if (cachedOpenings[nId] !== undefined && prevClosings[nId] === undefined) {
            prevClosings[nId] = Number(cachedOpenings[nId]);
          }
        });
      }

      // ── Step 3: Local IndexedDB drafts (offline fallback) ─────────────────────────────────
      try {
        const missingAfterSteps12 = nozzleIds.filter(
          (nId) => prevClosings[nId] === undefined,
        );
        if (missingAfterSteps12.length > 0 && station) {
          let localDrafts: any[] = [];
          try {
            // STRICT STATION ISOLATION & LEGACY MULTI-FACTOR COMPATIBILITY:
            // 1. Try indexed Dexie v5 query on stationId first
            localDrafts = await db.drafts
              .where('stationId')
              .equals(station)
              .filter((d: any) => pumpsToFetch.includes(d.pumpId))
              .toArray();

            // 2. If no indexed drafts found, check legacy unindexed drafts with strict cross-station guards
            if (localDrafts.length === 0) {
              const allDrafts = await db.drafts.toArray();
              const hasOtherStationScopedDrafts = allDrafts.some(
                (other: any) =>
                  typeof other?.stationId === "string" &&
                  other.stationId.trim() !== "" &&
                  other.stationId.trim().toLowerCase() !== station.toLowerCase(),
              );
              const legacyOptions = {
                usedFallbackConfig: !usedAuthoritativePumpMappings,
                hasOtherStationScopedDrafts,
              };
              localDrafts = allDrafts.filter((d: any) =>
                isUnambiguousStationDraft(
                  d,
                  station,
                  stationConfig?.stationName || profile?.StationName,
                  pumpsToFetch,
                  nozzleIds,
                  legacyOptions
                )
              );
            }
          } catch {
            try {
              const allDrafts = await db.drafts.toArray();
              const hasOtherStationScopedDrafts = allDrafts.some(
                (other: any) =>
                  typeof other?.stationId === "string" &&
                  other.stationId.trim() !== "" &&
                  other.stationId.trim().toLowerCase() !== station.toLowerCase(),
              );
              const legacyOptions = {
                usedFallbackConfig: !usedAuthoritativePumpMappings,
                hasOtherStationScopedDrafts,
              };
              localDrafts = allDrafts.filter((d: any) =>
                isUnambiguousStationDraft(
                  d,
                  station,
                  stationConfig?.stationName || profile?.StationName,
                  pumpsToFetch,
                  nozzleIds,
                  legacyOptions
                )
              );
            } catch {
              localDrafts = [];
            }
          }

          if (localDrafts && localDrafts.length > 0) {
            const sortedDrafts = localDrafts
              .sort(
                (a, b) =>
                  (b.shiftDate || "").localeCompare(a.shiftDate || "") ||
                  (b.createdAt || "").localeCompare(a.createdAt || ""),
              );
            const mostRecentDraft = sortedDrafts[0];
            if (mostRecentDraft?.nozzleReadings && Array.isArray(mostRecentDraft.nozzleReadings)) {
              mostRecentDraft.nozzleReadings.forEach((nr: any) => {
                if (nr.closingReading > 0 && prevClosings[nr.nozzleId] === undefined) {
                  prevClosings[nr.nozzleId] = Number(nr.closingReading);
                }
              });
            }
          }
        }
      } catch (e) {
        console.warn("Failed to fetch from IndexedDB drafts:", e);
      }

      // Save verified openings and rates to localStorage cache for offline persistence only when valid station is loaded
      try {
        if (openingsCacheKey && Object.keys(prevClosings).length > 0) {
          localStorage.setItem(openingsCacheKey, JSON.stringify(prevClosings));
        }
        if (station && station.toLowerCase() !== "default" && latestConfig && latestConfig.stationId) {
          const ratesCacheKey = `nozzle_rates_${station.toLowerCase()}`;
          localStorage.setItem(
            ratesCacheKey,
            JSON.stringify({
              cacheSchemaVersion: 2,
              schemaVersion: 2,
              hsd: hsdRate,
              msI: msIRate,
              msII: msIIRate,
              ...(latestConfig.speedVerified ? { speed: speedRate } : {}),
              cng: cngRate,
              perNozzle: nozzleRates
            })
          );
        }
      } catch {}

      // Read existing draft readings from localStorage to avoid overwriting typed values on refresh or app minimize
      const draftMap: Record<number, { closingReading: number; testing: number; openingReading?: number }> = {};
      if (draftStorageKey) {
        try {
          const savedDraft = localStorage.getItem(draftStorageKey);
          if (savedDraft) {
            const parsed = JSON.parse(savedDraft);
            if (parsed.nozzleRows && Array.isArray(parsed.nozzleRows)) {
              parsed.nozzleRows.forEach((r: any) => {
                if (r.nozzleId) {
                  draftMap[r.nozzleId] = {
                    closingReading: Number(r.closingReading) || 0,
                    testing: Number(r.testing) || 0,
                    openingReading: Number(r.openingReading) || 0,
                  };
                }
              });
            }
          }
        } catch (e) {
          console.error("Failed to read draft map for nozzle rows:", e);
        }
      }

      // Build updated nozzle rows while strictly PRESERVING user-typed closingReading & testing values
      setNozzleRows((currentRows) => {
        const currentMap = new Map<number, NozzleRow>();
        currentRows.forEach((r) => currentMap.set(r.nozzleId, r));

        return configRows.map((n, index) => {
          const rateResolution = validateNozzleRateResolution(latestConfig, n.fuelType, n.tankName);
          const rate = rateResolution.rate;

          const prevClosing = prevClosings[n.nozzleId] || 0;
          const existingRow = currentMap.get(n.nozzleId);
          const draftEntry = draftMap[n.nozzleId];

          // Opening reading: authoritative closing from previous shift, else 0 (manual entry mode)
          const opening = prevClosing > 0 ? parseFloat(Number(prevClosing).toFixed(2)) : 0;

          // Closing reading: ALWAYS preserve whatever the user actively typed in memory, else restore draft
          let closing = 0;
          if (existingRow && existingRow.closingReading > 0) {
            closing = existingRow.closingReading;
          } else if (draftEntry && draftEntry.closingReading && draftEntry.closingReading >= opening) {
            closing = draftEntry.closingReading;
          }

          // Testing: preserve existing user input or draft
          let testing = 0;
          if (existingRow && existingRow.testing !== undefined && existingRow.testing > 0) {
            testing = existingRow.testing;
          } else if (draftEntry?.testing) {
            testing = draftEntry.testing;
          }

          return {
            rowId: index + 1,
            nozzleId: n.nozzleId,
            fuelType: n.fuelType,
            tankName: n.tankName,
            openingReading: opening,
            closingReading: closing,
            rate,
            rateError: rateResolution.error,
            isOpeningReadOnly: prevClosing > 0,
            pumpId: n.pumpId,
            testing,
          };
        });
      });
    } catch (err) {
      console.error("Failed to load nozzle config:", err);
      setNozzleError(
        "Failed to load nozzle configuration. Please check your connection and try again.",
      );
    } finally {
      setNozzleLoading(false);
    }
  }

  useEffect(() => {
    if (profile && pumpId > 0 && lastLoadedPumpRef.current !== pumpId) {
      lastLoadedPumpRef.current = pumpId;
      loadNozzleConfig();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [pumpId, profile?.id]);

  function updateNozzle(
    rowId: number,
    field: keyof DraftNozzleReading,
    value: string | number,
  ) {
    let parsedValue: number | string = value;
    if (field === "openingReading" || field === "closingReading" || field === "rate" || field === "testing") {
      if (typeof value === "string") {
        if (value.trim() === "") {
          parsedValue = 0;
        } else {
          const num = parseFloat(value);
          parsedValue = isNaN(num) ? 0 : num;
        }
      } else {
        parsedValue = typeof value === "number" && !isNaN(value) ? value : 0;
      }
    }
    setNozzleRows((prev) =>
      prev.map((r) =>
        r.rowId === rowId
          ? { ...r, [field]: parsedValue }
          : r,
      ),
    );
  }

  // ── Computed totals ──────────────────────────────────────────
  const grossSales = nozzleRows.reduce(
    (sum, r) => sum + Math.max(0, (Number(r.closingReading) || 0) - (Number(r.openingReading) || 0)) * (Number(r.rate) || 0),
    0,
  );
  const phonePeSlotConf = getTypeSlotConfig("PHONEPE");
  const creditCardSlotConf = getTypeSlotConfig("CREDIT_CARD");
  const petroCardSlotConf = getTypeSlotConfig("PETROCARD");

  const phonePeManualAmt =
    shiftType === "B"
      ? (phonePeSlotConf.enableDay ? phonePeDay : 0)
      : isSplitEnabledForType("PHONEPE")
        ? ((phonePeSlotConf.enableMorning ? phonePeMorning : 0) + (phonePeSlotConf.enableNight ? phonePeNight : 0))
        : (phonePeMorning || 0);

  const creditCardManualAmt =
    shiftType === "B"
      ? (creditCardSlotConf.enableDay ? creditCardDay : 0)
      : isSplitEnabledForType("CREDIT_CARD")
        ? ((creditCardSlotConf.enableMorning ? creditCardMorning : 0) + (creditCardSlotConf.enableNight ? creditCardNight : 0))
        : (creditCardMorning || 0);

  const petroCardManualAmt =
    shiftType === "B"
      ? (petroCardSlotConf.enableDay ? petroCardDay : 0)
      : isSplitEnabledForType("PETROCARD")
        ? ((petroCardSlotConf.enableMorning ? petroCardMorning : 0) + (petroCardSlotConf.enableNight ? petroCardNight : 0))
        : (petroCardMorning || 0);

  const phonePeTidTotal = getManualTidTotalForType("PHONEPE");
  const cardTidTotal = getManualTidTotalForType("CREDIT_CARD");
  const petroTidTotal = getManualTidTotalForType("PETROCARD");

  const phonePeTxTotal = getMachineTotalForType("PHONEPE");
  const cardTxTotal = getMachineTotalForType("CREDIT_CARD");
  const petroTxTotal = getMachineTotalForType("PETROCARD");

  const phonePeItemizedTotal = phonePeTidTotal + (otpMachineTrackingEnabled ? phonePeTxTotal : 0);
  const effectivePhonePeTotal = phonePeItemizedTotal > 0
    ? phonePeItemizedTotal
    : (isManualEnabled("PHONEPE") ? phonePeManualAmt : 0);

  const cardItemizedTotal = cardTidTotal + (otpMachineTrackingEnabled ? cardTxTotal : 0);
  const effectiveCreditCardTotal = cardItemizedTotal > 0
    ? cardItemizedTotal
    : (isManualEnabled("CREDIT_CARD") ? creditCardManualAmt : 0);

  const petroItemizedTotal = petroTidTotal + (otpMachineTrackingEnabled ? petroTxTotal : 0);
  const effectivePetroCardTotal = petroItemizedTotal > 0
    ? petroItemizedTotal
    : (isManualEnabled("PETROCARD") ? petroCardManualAmt : 0);

  const allDynamicTypeCodes = Array.from(
    new Set([
      ...(stationConfig?.collectionTypes || []).map((c) => c.code),
      ...Object.keys(dynamicValues),
      ...Object.keys(manualDynamicAmounts),
      ...manualTidTransactions.map((t) => t.collectionTypeCode),
      ...machineTransactions.map((t) => t.collectionTypeCode),
    ])
  );

  const getDynamicTypeEffectiveTotal = (code: string) => {
    const ct = (stationConfig?.collectionTypes || []).find((c) => c.code.toUpperCase() === code.toUpperCase());
    const isTidEligible = Boolean(ct?.hasTidBatch);
    const manualTidSum = isTidEligible && multiTidTransactionsEnabled ? getManualTidTotalForType(code) : 0;
    const txTotal = otpMachineTrackingEnabled ? getMachineTotalForType(code) : 0;
    const itemizedTotal = manualTidSum + txTotal;
    if (itemizedTotal > 0) {
      return itemizedTotal;
    }
    return manualDynamicAmounts[code] || 0;
  };

  const dynamicTotal = allDynamicTypeCodes.reduce((sum, code) => {
    const clean = code.toUpperCase().replace(/_/g, "");
    if (clean === "PHONEPE" || clean === "PETROCARD" || clean === "CASHDEPOSIT") return sum;
    if (clean === "CREDITCARD" || clean === "CREDITDEBITCARD" || clean === "PINELABSCARD" || clean === "PINELABCARD" || clean === "PINELABS") {
      if (isPineLabsTidEnabled) return sum;
    }
    return sum + getDynamicTypeEffectiveTotal(code);
  }, 0);

  const creditTotal = debtorEntries.reduce((sum, d) => sum + d.amount, 0);
  const totalTesting = nozzleRows.reduce(
    (sum, r) => sum + (Number(r.testing) || 0) * (Number(r.rate) || 0),
    0,
  );

  const shiftOilTotal = availableProducts
    .filter((p) => p.category === "Oil")
    .reduce(
      (sum, p) => sum + (salesQuantities[p.id] || 0) * p.defaultSaleRate,
      0,
    );

  const shiftDefTotal = availableProducts
    .filter((p) => p.category === "DEF")
    .reduce(
      (sum, p) => sum + (salesQuantities[p.id] || 0) * p.defaultSaleRate,
      0,
    );

  const grandProductSales = shiftOilTotal + shiftDefTotal;
  const netFuelSales = Math.max(0, grossSales - totalTesting);
  const totalSalesLiability = netFuelSales + grandProductSales;

  const isDrawerOrDigitalRepaymentMode = (mode?: string) => {
    const trimmed = (mode || "Cash").trim();
    const compact = trimmed.toUpperCase().replace(/[\s_\-/]/g, "");
    const activeMatched = (stationConfig?.collectionTypes || []).some((ct) => {
      if (ct.isActive === false) return false;
      const cCode = (ct.code || "").toUpperCase().replace(/[\s_\-/]/g, "");
      const cDisp = (ct.displayName || "").toUpperCase().replace(/[\s_\-/]/g, "");
      return compact === cCode || compact === cDisp;
    });
    if (activeMatched) return true;
    return !["BANKTRANSFER", "CHEQUE", "CHECK", "NEFT", "RTGS", "IMPS"].includes(compact);
  };

  const settledDebtorRepaymentsTotal = debtorRepayments.reduce(
    (sum, r) =>
      sum +
      (r.amount > 0 && isDrawerOrDigitalRepaymentMode(r.paymentMode)
        ? r.amount
        : 0),
    0,
  );

  const kpTotal = khandhareEntries.reduce((sum, item) => sum + item.amount, 0);
  const qrTotal = qrPayments.reduce((sum, item) => sum + item.amount, 0);
  const totalExpenses = expense + kpTotal;
  const totalCollections =
    cash +
    cashDeposit +
    (cash3Enabled ? cash3Amount : 0) +
    effectivePhonePeTotal +
    effectiveCreditCardTotal +
    effectivePetroCardTotal +
    qrTotal +
    creditTotal +
    totalExpenses +
    dynamicTotal -
    collectionReduction;
  const mismatch =
    totalCollections - (totalSalesLiability + settledDebtorRepaymentsTotal);

  // ── Validation ───────────────────────────────────────────────
  function validateReadings(): string[] {
    const errs: string[] = [];
    if (nozzleRows.length === 0) {
      errs.push(
        "No nozzle readings loaded. Please reload the page or contact your manager.",
      );
      return errs;
    }
    nozzleRows.forEach((r) => {
      const open = Number(r.openingReading) || 0;
      const close = Number(r.closingReading) || 0;
      const test = Number(r.testing) || 0;
      const rate = Number(r.rate) || 0;
      const salesLtrs = Math.max(0, close - open);

      if (close < open)
        errs.push(
          `Nozzle ${r.nozzleId} (${r.fuelType}): Closing reading (${close}) cannot be less than opening reading (${open})`,
        );
      if (test > 0 && test > salesLtrs)
        errs.push(
          `Nozzle ${r.nozzleId} (${r.fuelType}): Testing (${test} Ltr) cannot exceed dispensed fuel (${salesLtrs.toFixed(2)} Ltr)`,
        );
      if (open < 0 || close < 0 || test < 0)
        errs.push(`Nozzle ${r.nozzleId}: Negative values are not allowed`);
      if (r.rateError) {
        errs.push(`Nozzle ${r.nozzleId} (${r.fuelType}): ${r.rateError}`);
      } else if (rate <= 0) {
        errs.push(`Nozzle ${r.nozzleId} (${r.fuelType}): Valid fuel rate is required. Please verify station settings.`);
      }
      const isSpeed = (r.fuelType || '').toUpperCase().includes('SPEED') || (r.tankName || '').toUpperCase().includes('SPEED');
      const hasNetSale = salesLtrs > test;
      if (isSpeed && hasNetSale && !stationConfig?.speedVerified) {
        errs.push(`Nozzle ${r.nozzleId} (${r.fuelType}): SPEED nozzle rate could not be verified from station configuration. Please connect to the internet or contact manager.`);
      }
    });
    return errs;
  }

  function validateCollections(): string[] {
    const errs: string[] = [];
    if (totalCollections < 0) errs.push("Total collections cannot be negative");
    if (collectionReduction < 0) {
      errs.push("Collection reduction amount cannot be negative.");
    }
    if (collectionReduction > 0 && (!collectionReductionRemark || !collectionReductionRemark.trim())) {
      errs.push("Collection reduction remark is required when reduction amount is greater than 0.");
    }
    if (Math.abs(mismatch) > 10000)
      errs.push(
        `Mismatch of ₹${mismatch.toFixed(2)} is unusually high. Please verify readings.`,
      );

    const checkSlot = (
      label: string,
      amt: number,
      tid: string,
      batch: string,
      requireTid = true,
      requireBatch = true,
    ) => {
      if (amt > 0) {
        if (requireTid && (!tid || !tid.trim())) {
          errs.push(`${label}: TID is required when amount is greater than 0.`);
        }
        if (requireBatch && (!batch || !batch.trim())) {
          errs.push(
            `${label}: Batch number is required when amount is greater than 0.`,
          );
        }
      }
    };

    if (shiftType === "B") {
      checkSlot(
        "PhonePe (Day)",
        phonePeDay,
        phonePeTidDay,
        phonePeBatchDay,
        isPhonePeTidVisible,
        isPhonePeBatchVisible,
      );
      checkSlot(
        "PineLabs Credit Card (Day)",
        creditCardDay,
        creditCardTidDay,
        creditCardBatchDay,
      );
      checkSlot(
        "Petro Card (Day)",
        petroCardDay,
        petroCardTidDay,
        petroCardBatchDay,
      );
    } else {
      checkSlot(
        "PhonePe (Morning)",
        phonePeMorning,
        phonePeTidMorning,
        phonePeBatchMorning,
        isPhonePeTidVisible,
        isPhonePeBatchVisible,
      );
      checkSlot(
        "PhonePe (Night)",
        phonePeNight,
        phonePeTidNight,
        phonePeBatchNight,
        isPhonePeTidVisible,
        isPhonePeBatchVisible,
      );
      checkSlot(
        "PineLabs Credit Card (Morning)",
        creditCardMorning,
        creditCardTidMorning,
        creditCardBatchMorning,
      );
      checkSlot(
        "PineLabs Credit Card (Night)",
        creditCardNight,
        creditCardTidNight,
        creditCardBatchNight,
      );
      checkSlot(
        "Petro Card (Morning)",
        petroCardMorning,
        petroCardTidMorning,
        petroCardBatchMorning,
      );
      checkSlot(
        "Petro Card (Night)",
        petroCardNight,
        petroCardTidNight,
        petroCardBatchNight,
      );
    }

    return errs;
  }



  // ── Submit ───────────────────────────────────────────────────
  async function handleSubmit() {
    if (!profile) return;
    if (submittingRef.current || isSubmitting || syncing) return;

    setError("");

    const readingErrs = validateReadings();
    const collectionErrs = validateCollections();
    const allErrs = [...readingErrs, ...collectionErrs];
    if (allErrs.length > 0) {
      setValidationErrors(allErrs);
      const errBox = document.getElementById("validation-errors-box");
      if (errBox) {
        errBox.scrollIntoView({ behavior: "smooth" });
      } else {
        window.scrollTo({ top: 0, behavior: "smooth" });
      }
      return;
    }
    setValidationErrors([]);

    submittingRef.current = true;
    const phonePeHasItemized = getManualTidTotalForType("PHONEPE") + getMachineTotalForType("PHONEPE") > 0;
    const cardHasItemized = getManualTidTotalForType("CREDIT_CARD") + getMachineTotalForType("CREDIT_CARD") > 0;
    const petroHasItemized = getManualTidTotalForType("PETROCARD") + getMachineTotalForType("PETROCARD") > 0;

    const cardSwipes = [];
    const settlementsList = [];
    if (shiftType === "B") {
      if ((!isTidOrOtpEnabledForType("PHONEPE") || !phonePeHasItemized) && isManualEnabled("PHONEPE") && phonePeSlotConf.enableDay && phonePeDay > 0) {
        cardSwipes.push({
          mode: "PhonePe Day",
          amount: phonePeDay,
          tid: phonePeTidDay,
          batch: phonePeBatchDay,
        });
        settlementsList.push({
          paymentType: "PhonePe",
          period: "Day",
          amount: phonePeDay,
          tid: phonePeTidDay,
          batch: phonePeBatchDay,
          businessDate: shiftDate,
          operationalShift: "B",
        });
      }
      if ((!isTidOrOtpEnabledForType("CREDIT_CARD") || !cardHasItemized) && isManualEnabled("CREDIT_CARD") && creditCardSlotConf.enableDay && creditCardDay > 0) {
        cardSwipes.push({
          mode: "Credit Card Day",
          amount: creditCardDay,
          tid: creditCardTidDay,
          batch: creditCardBatchDay,
        });
        settlementsList.push({
          paymentType: "CreditCard",
          period: "Day",
          amount: creditCardDay,
          tid: creditCardTidDay,
          batch: creditCardBatchDay,
          businessDate: shiftDate,
          operationalShift: "B",
        });
      }
      if ((!isTidOrOtpEnabledForType("PETROCARD") || !petroHasItemized) && isManualEnabled("PETROCARD") && petroCardSlotConf.enableDay && petroCardDay > 0) {
        cardSwipes.push({
          mode: "PetroCard Day",
          amount: petroCardDay,
          tid: petroCardTidDay,
          batch: petroCardBatchDay,
        });
        settlementsList.push({
          paymentType: "PetroCard",
          period: "Day",
          amount: petroCardDay,
          tid: petroCardTidDay,
          batch: petroCardBatchDay,
          businessDate: shiftDate,
          operationalShift: "B",
        });
      }
    } else {
      if ((!isTidOrOtpEnabledForType("PHONEPE") || !phonePeHasItemized) && isManualEnabled("PHONEPE")) {
        if (isSplitEnabledForType("PHONEPE")) {
          if (phonePeSlotConf.enableMorning && phonePeMorning > 0) {
            cardSwipes.push({
              mode: "PhonePe Morning",
              amount: phonePeMorning,
              tid: phonePeTidMorning,
              batch: phonePeBatchMorning,
            });
            settlementsList.push({
              paymentType: "PhonePe",
              period: "Morning",
              amount: phonePeMorning,
              tid: phonePeTidMorning,
              batch: phonePeBatchMorning,
              businessDate: shiftDate,
              operationalShift: "A",
            });
          }
          if (phonePeSlotConf.enableNight && phonePeNight > 0) {
            cardSwipes.push({
              mode: "PhonePe Night",
              amount: phonePeNight,
              tid: phonePeTidNight,
              batch: phonePeBatchNight,
            });
            settlementsList.push({
              paymentType: "PhonePe",
              period: "Night",
              amount: phonePeNight,
              tid: phonePeTidNight,
              batch: phonePeBatchNight,
              businessDate: shiftDate,
              operationalShift: "A",
            });
          }
        } else if (phonePeMorning > 0) {
          cardSwipes.push({
            mode: "PhonePe",
            amount: phonePeMorning,
            tid: phonePeTidMorning,
            batch: phonePeBatchMorning,
          });
          settlementsList.push({
            paymentType: "PhonePe",
            period: "Morning",
            amount: phonePeMorning,
            tid: phonePeTidMorning,
            batch: phonePeBatchMorning,
            businessDate: shiftDate,
            operationalShift: "A",
          });
        }
      }

      if ((!isTidOrOtpEnabledForType("CREDIT_CARD") || !cardHasItemized) && isManualEnabled("CREDIT_CARD")) {
        if (isSplitEnabledForType("CREDIT_CARD")) {
          if (creditCardSlotConf.enableMorning && creditCardMorning > 0) {
            cardSwipes.push({
              mode: "Credit Card Morning",
              amount: creditCardMorning,
              tid: creditCardTidMorning,
              batch: creditCardBatchMorning,
            });
            settlementsList.push({
              paymentType: "CreditCard",
              period: "Morning",
              amount: creditCardMorning,
              tid: creditCardTidMorning,
              batch: creditCardBatchMorning,
              businessDate: shiftDate,
              operationalShift: "A",
            });
          }
          if (creditCardSlotConf.enableNight && creditCardNight > 0) {
            cardSwipes.push({
              mode: "Credit Card Night",
              amount: creditCardNight,
              tid: creditCardTidNight,
              batch: creditCardBatchNight,
            });
            settlementsList.push({
              paymentType: "CreditCard",
              period: "Night",
              amount: creditCardNight,
              tid: creditCardTidNight,
              batch: creditCardBatchNight,
              businessDate: shiftDate,
              operationalShift: "A",
            });
          }
        } else if (creditCardMorning > 0) {
          cardSwipes.push({
            mode: "Credit Card",
            amount: creditCardMorning,
            tid: creditCardTidMorning,
            batch: creditCardBatchMorning,
          });
          settlementsList.push({
            paymentType: "CreditCard",
            period: "Morning",
            amount: creditCardMorning,
            tid: creditCardTidMorning,
            batch: creditCardBatchMorning,
            businessDate: shiftDate,
            operationalShift: "A",
          });
        }
      }

      if ((!isTidOrOtpEnabledForType("PETROCARD") || !petroHasItemized) && isManualEnabled("PETROCARD")) {
        if (isSplitEnabledForType("PETROCARD")) {
          if (petroCardSlotConf.enableMorning && petroCardMorning > 0) {
            cardSwipes.push({
              mode: "PetroCard Morning",
              amount: petroCardMorning,
              tid: petroCardTidMorning,
              batch: petroCardBatchMorning,
            });
            settlementsList.push({
              paymentType: "PetroCard",
              period: "Morning",
              amount: petroCardMorning,
              tid: petroCardTidMorning,
              batch: petroCardBatchMorning,
              businessDate: shiftDate,
              operationalShift: "A",
            });
          }
          if (petroCardSlotConf.enableNight && petroCardNight > 0) {
            cardSwipes.push({
              mode: "PetroCard Night",
              amount: petroCardNight,
              tid: petroCardTidNight,
              batch: petroCardBatchNight,
            });
            settlementsList.push({
              paymentType: "PetroCard",
              period: "Night",
              amount: petroCardNight,
              tid: petroCardTidNight,
              batch: petroCardBatchNight,
              businessDate: shiftDate,
              operationalShift: "A",
            });
          }
        } else if (petroCardMorning > 0) {
          cardSwipes.push({
            mode: "PetroCard",
            amount: petroCardMorning,
            tid: petroCardTidMorning,
            batch: petroCardBatchMorning,
          });
          settlementsList.push({
            paymentType: "PetroCard",
            period: "Morning",
            amount: petroCardMorning,
            tid: petroCardTidMorning,
            batch: petroCardBatchMorning,
            businessDate: shiftDate,
            operationalShift: "A",
          });
        }
      }
    }

    const dynamicItemsPayload: any[] = [];

    // 1. Ingest itemized manual TID transactions with their stable transactionId (strictly excluding manual-only types)
    manualTidTransactions.forEach((tx) => {
      const ct = (stationConfig?.collectionTypes || []).find((c) => c.code.toUpperCase() === tx.collectionTypeCode.toUpperCase());
      if (ct && isManualOnlyType(ct)) return;
      if (tx.amount > 0) {
        dynamicItemsPayload.push({
          transactionId: tx.id,
          collectionTypeCode: tx.collectionTypeCode,
          amount: tx.amount,
          tid: tx.tid || "",
          batch: tx.batch || "",
          slot: tx.slot || (shiftType === "B" ? "Day" : "Morning"),
          otp: "",
        });
      }
    });

    // 2. Ingest manual scalar dynamic collection amounts (when itemized swipes are 0)
    manualOnlyTypes.forEach((t) => {
      const itemizedForType = (getManualTidTotalForType(t.code) || 0) + (getMachineTotalForType(t.code) || 0);
      if (itemizedForType > 0) return;
      const amt = manualDynamicAmounts[t.code] || 0;
      if (amt > 0) {
        dynamicItemsPayload.push({
          transactionId: `manual-scalar-${t.code.toLowerCase()}`,
          collectionTypeCode: t.code,
          amount: amt,
          tid: "",
          batch: "",
          slot: shiftType === "B" ? "Day" : "Morning",
          otp: "",
        });
      }
    });

    const profileStation = (profile?.StationId || "").trim();
    const rawProfileStation = ((profile as any)?.station_id || "").trim();
    if (profileStation && rawProfileStation && profileStation.toLowerCase() !== rawProfileStation.toLowerCase()) {
      setError("Cannot submit shift: Conflicting station identity detected in session. Please sign out and sign in again.");
      setIsSubmitting(false);
      submittingRef.current = false;
      return;
    }
    const activeStation = profileStation || rawProfileStation;
    if (!activeStation) {
      setError("Cannot submit shift: Missing authenticated station identity. Please sign out and sign in again.");
      setIsSubmitting(false);
      submittingRef.current = false;
      return;
    }
    if (stationConfig?.stationId && stationConfig.stationId.trim().toLowerCase() !== activeStation.toLowerCase()) {
      setError("Cannot submit shift: Station identity mismatch between session and station configuration. Please refresh and try again.");
      setIsSubmitting(false);
      submittingRef.current = false;
      return;
    }

    const draftData = {
      formatVersion: 3,
      stationId: activeStation,
      pumpId,
      connectedPumpId: connectedPumps.length > 0 ? connectedPumps[0] : null,
      connectedPumpIds: connectedPumps,
      shiftDate,
      shiftType: shiftType as "A" | "B" | "C",
      stationName: stationConfig?.stationName || profile?.StationName || "",
      personalLedgerName: personalLedgerName,
      notes,
      nozzleReadings: nozzleRows.map(
        ({ rowId: _r, isOpeningReadOnly, ...rest }) => rest,
      ),
      cash,
      upi: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? 0 : (isManualEnabled("PHONEPE") ? phonePeManualAmt : 0),
      card: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? 0 : (isManualEnabled("CREDIT_CARD") ? creditCardManualAmt : 0),
      petroCard: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? 0 : (isManualEnabled("PETROCARD") ? petroCardManualAmt : 0),
      cashDeposit,
      others: 0,
      credit: creditTotal,
      expense,
      expenseNotes,
      expenseEntries: expenseEntries.map((e) => ({
        description: e.description,
        amount: e.amount,
      })),
      short: 0,
      excess: 0,
      cardSwipeDetails: cardSwipes,
      machineTransactions,
      manualTidTransactions,
      manualDynamicAmounts,
      dynamicItems: dynamicItemsPayload,
      dynamicCollectionValues: dynamicValues,
      settlements: settlementsList,
      debtorEntries,
      personalDebtors: [],
      khandhareEntries,
      qrPayments: qrPayments.map((q) => ({
        targetDsmName: q.targetDsmName && q.targetDsmName.trim() ? q.targetDsmName.trim() : "General QR",
        amount: q.amount,
        tid: q.tid,
        batch: q.batch,
        slot: q.slot,
      })),
      cash1Amount,
      cash1Denominations: cash1DenominationsEnabled
        ? {
            denom500: cash1Denom500,
            denom200: cash1Denom200,
            denom100: cash1Denom100,
            denom50: 0,
            denom20: 0,
            denom10: 0,
            coins: 0,
          }
        : null,
      cashDenominations: {
        denom500,
        denom200,
        denom100,
        denom50: 0,
        denom20: 0,
        denom10: 0,
        coins: 0,
      },
      cash3: cash3Amount,
      cash3Amount: cash3Amount,
      cash3Denominations: {
        denom500: cash3Denom500,
        denom200: cash3Denom200,
        denom100: cash3Denom100,
        denom50: cash3Denom50,
        denom20: cash3Denom20,
        denom10: cash3Denom10,
        coins: cash3Coins,
      },
      debtorRepayments: debtorRepayments.map((r) => ({
        debtorName: r.debtorName,
        paymentMode: r.paymentMode,
        amount: r.amount,
        notes: r.notes || "",
        dsmName: r.dsmName || profile?.FullName || "",
      })),
      testingEntries: nozzleRows
        .filter((r) => (r.testing || 0) > 0)
        .map((r) => ({
          nozzleId: r.nozzleId,
          fuelType: r.fuelType,
          amount: r.testing || 0,
          pumpId: r.pumpId || pumpId,
        })),
      phonePeMorning: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? 0 : phonePeMorning,
      phonePeTidMorning: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? "" : phonePeTidMorning,
      phonePeBatchMorning: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? "" : phonePeBatchMorning,
      phonePeDay: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? 0 : phonePeDay,
      phonePeTidDay: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? "" : phonePeTidDay,
      phonePeBatchDay: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? "" : phonePeBatchDay,
      phonePeNight: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? 0 : phonePeNight,
      phonePeTidNight: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? "" : phonePeTidNight,
      phonePeBatchNight: (isTidOrOtpEnabledForType("PHONEPE") && phonePeHasItemized) ? "" : phonePeBatchNight,
      creditCardMorning: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? 0 : creditCardMorning,
      creditCardTidMorning: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? "" : creditCardTidMorning,
      creditCardBatchMorning: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? "" : creditCardBatchMorning,
      creditCardDay: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? 0 : creditCardDay,
      creditCardTidDay: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? "" : creditCardTidDay,
      creditCardBatchDay: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? "" : creditCardBatchDay,
      creditCardNight: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? 0 : creditCardNight,
      creditCardTidNight: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? "" : creditCardTidNight,
      creditCardBatchNight: (isTidOrOtpEnabledForType("CREDIT_CARD") && cardHasItemized) ? "" : creditCardBatchNight,
      petroCardMorning: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? 0 : petroCardMorning,
      petroCardTidMorning: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? "" : petroCardTidMorning,
      petroCardBatchMorning: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? "" : petroCardBatchMorning,
      petroCardDay: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? 0 : petroCardDay,
      petroCardTidDay: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? "" : petroCardTidDay,
      petroCardBatchDay: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? "" : petroCardBatchDay,
      petroCardNight: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? 0 : petroCardNight,
      petroCardTidNight: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? "" : petroCardTidNight,
      petroCardBatchNight: (isTidOrOtpEnabledForType("PETROCARD") && petroHasItemized) ? "" : petroCardBatchNight,
      oilDefSales: availableProducts
        .filter((p) => (salesQuantities[p.id] || 0) > 0)
        .map((p) => ({
          productId: p.id,
          productName: p.productName,
          category: p.category,
          unit: p.unit,
          quantity: salesQuantities[p.id],
          price: p.defaultSaleRate,
          total: (salesQuantities[p.id] || 0) * p.defaultSaleRate,
        })),
      collectionReduction,
      collectionReductionRemark,
    };

    const submittedCollectionsVersion = latestSavedVersionRef.current;

    try {
      if (!online) {
        const saved = await saveDraft({
          ...draftData,
          status: "queued",
        } as Parameters<typeof saveDraft>[0]);
        if (saved) {
          setSuccess(true);
          if (collectionsStorageKey) {
            try {
              await clearShiftCollectionsDraftIfMatching(collectionsStorageKey, submittedCollectionsVersion);
            } catch (clearErr) {
              console.warn("Failed to clear local collections draft after queued save:", clearErr);
            }
          }
        }
        return;
      }

      const savedDraft = await saveDraft(
        draftData as Parameters<typeof saveDraft>[0],
      );
      const err = await submitToSupabase(
        savedDraft,
        profile.id,
        activeStation,
      );
      if (err) {
        setError(err);
      } else {
        setSuccess(true);
        if (collectionsStorageKey) {
          try {
            await clearShiftCollectionsDraftIfMatching(collectionsStorageKey, submittedCollectionsVersion);
          } catch (clearErr) {
            console.warn("Failed to clear local collections draft after submission:", clearErr);
          }
        }
      }
    } catch (e: any) {
      setError(e?.message || "An unexpected error occurred during submission.");
    } finally {
      setIsSubmitting(false);
      submittingRef.current = false;
    }
  }

  if (success) {
    return (
      <div className="screen success-screen">
        <div className="success-card">
          <CheckCircle2 size={64} className="success-icon" />
          <h1 className="success-title">
            {online ? "Submitted!" : "Saved Offline!"}
          </h1>
          <p className="success-msg">
            {online
              ? "Your shift entry has been submitted for manager approval."
              : "Your entry is saved and will be submitted when you're back online."}
          </p>
          <button
            id="back-to-dashboard-btn"
            className="btn-primary"
            onClick={onBack}
          >
            Back to Dashboard
          </button>
        </div>
      </div>
    );
  }

  return (
    <div className="screen submit-screen">
      {/* Header */}
      <header className="app-header">
        <button className="icon-btn" onClick={onBack} aria-label="Back">
          <ArrowLeft size={22} />
        </button>
        <span className="header-title">New Shift Entry</span>
        {!online && (
          <div className="offline-badge">
            <WifiOff size={16} />
            <span>Offline</span>
          </div>
        )}
      </header>

      <main className="submit-main" style={{ paddingBottom: "30px" }}>
        <div className="form-section" id="single-page-shift-entry">
          {/* ── SECTION 1: SHIFT INFO & NOZZLE READINGS ── */}
          <h2 className="section-heading">Shift Information</h2>

          {/* Pump & Shift — read-only, assigned by manager */}
          <div className="field-row-2">
            <div className="field-group">
              <label className="field-label">Assigned Pump</label>
              <div
                className="field-input"
                style={{
                  background: "#1e293b",
                  display: "flex",
                  alignItems: "center",
                  minHeight: "42px",
                  paddingLeft: "12px",
                  fontWeight: "bold",
                  color: "#f8fafc",
                  borderRadius: "0.375rem",
                }}
              >
                Pump {pumpId}
                {(() => {
                  const cPumps = Array.isArray(profile?.ConnectedPumps)
                    ? profile.ConnectedPumps
                    : (profile?.ConnectedPump ? [profile.ConnectedPump] : []);
                  return cPumps.length > 0
                    ? ` + ${cPumps.map((p) => `Pump ${p}`).join(" + ")} (Connected)`
                    : "";
                })()}
              </div>
              {(() => {
                const cPumps = Array.isArray(profile?.ConnectedPumps)
                  ? profile.ConnectedPumps
                  : (profile?.ConnectedPump ? [profile.ConnectedPump] : []);
                return cPumps.length > 0 ? (
                  <span
                    style={{
                      fontSize: "0.7rem",
                      color: "#38bdf8",
                      marginTop: "4px",
                      display: "block",
                      lineHeight: "1.2",
                    }}
                  >
                    ℹ️ You are entering readings for Pump {pumpId} and
                    Connected {cPumps.map((p) => `Pump ${p}`).join(", ")}.
                  </span>
                ) : null;
              })()}
            </div>
            <div className="field-group">
              <label className="field-label">Assigned Shift</label>
              <div
                className="field-input"
                style={{
                  background: "#1e293b",
                  display: "flex",
                  alignItems: "center",
                  minHeight: "42px",
                  paddingLeft: "12px",
                  fontWeight: "bold",
                  color: "#f8fafc",
                  borderRadius: "0.375rem",
                }}
              >
                Shift {shiftType} ({shiftType === "A" ? "Night/Morning" : "Day"})
              </div>
            </div>
          </div>

          <div className="field-group">
            <label className="field-label">Shift Date</label>
            <div
              className="field-input"
              style={{
                background: "#1e293b",
                display: "flex",
                alignItems: "center",
                minHeight: "42px",
                paddingLeft: "12px",
                fontWeight: "bold",
                color: "#f8fafc",
                borderRadius: "0.375rem",
              }}
            >
              {formatYMDForDisplay(shiftDate)}
            </div>
          </div>

          <div
            style={{
              display: "flex",
              justifyContent: "space-between",
              alignItems: "center",
              marginTop: "1.5rem",
              marginBottom: "0.5rem",
            }}
          >
            <h2 className="section-heading" style={{ margin: 0 }}>
              Nozzle Readings
            </h2>
            <button
              type="button"
              className="btn-outline"
              style={{
                padding: "4px 10px",
                fontSize: "0.75rem",
                display: "flex",
                alignItems: "center",
                gap: "6px",
                borderColor: "#3b82f6",
                color: "#60a5fa",
              }}
              onClick={loadNozzleConfig}
              disabled={nozzleLoading}
            >
              <RefreshCw size={13} className={nozzleLoading ? "spin" : ""} />
              {nozzleLoading ? "Refreshing..." : "Refresh Readings"}
            </button>
          </div>

          {/* Loading / Error states for nozzle config */}
          {nozzleLoading ? (
            <div
              style={{
                display: "flex",
                alignItems: "center",
                gap: "10px",
                padding: "20px",
                background: "#1e293b",
                borderRadius: "0.5rem",
                color: "#94a3b8",
              }}
            >
              <Loader2 size={20} className="spin" />
              <span>Loading nozzle configuration for Pump {pumpId}...</span>
            </div>
          ) : nozzleError ? (
            <div className="validation-errors">
              <AlertTriangle size={16} />
              <span style={{ flex: 1 }}>{nozzleError}</span>
              <button
                className="btn-outline"
                style={{ padding: "4px 12px", fontSize: "0.75rem" }}
                onClick={loadNozzleConfig}
              >
                <RefreshCw size={14} /> Retry
              </button>
            </div>
          ) : null}

          {!nozzleLoading &&
            !nozzleError &&
            nozzleRows.map((row) => (
              <div key={row.rowId} className="nozzle-card">
                <div
                  className="nozzle-card-header"
                  style={{
                    borderBottom: "1px solid #334155",
                    paddingBottom: "8px",
                    marginBottom: "12px",
                  }}
                >
                  <span
                    className="nozzle-num"
                    style={{ fontSize: "1.05rem", fontWeight: "bold" }}
                  >
                    Nozzle {row.nozzleId} ({row.fuelType})
                  </span>
                  <span
                    style={{
                      fontSize: "0.85rem",
                      color: "#94a3b8",
                      fontWeight: "500",
                    }}
                  >
                    Rate: ₹{row.rate.toFixed(2)} / L
                  </span>
                </div>
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "1fr 1fr 1fr",
                    gap: "8px",
                  }}
                >
                  <div
                    className="field-group"
                    style={{ marginBottom: "8px" }}
                  >
                    <label
                      className="field-label"
                      style={{ fontSize: "0.75rem" }}
                    >
                      Opening (L)
                    </label>
                    <input
                      type="number"
                      className="field-input"
                      value={
                        row.isOpeningReadOnly
                          ? (Number(row.openingReading) || 0).toFixed(2)
                          : row.openingReading || ""
                      }
                      step="0.01"
                      min="0"
                      readOnly={row.isOpeningReadOnly}
                      style={
                        row.isOpeningReadOnly
                          ? {
                              backgroundColor: "#1e293b",
                              color: "#64748b",
                              border: "1px solid #334155",
                              cursor: "not-allowed",
                              padding: "6px",
                            }
                          : { padding: "6px" }
                      }
                      onChange={(e) =>
                        updateNozzle(
                          row.rowId,
                          "openingReading",
                          e.target.value,
                        )
                      }
                    />
                  </div>
                  <div
                    className="field-group"
                    style={{ marginBottom: "8px" }}
                  >
                    <label
                      className="field-label"
                      style={{ fontSize: "0.75rem" }}
                    >
                      Closing (L)
                    </label>
                    <input
                      type="number"
                      className={`field-input ${Number(row.closingReading) < Number(row.openingReading) && Number(row.closingReading) > 0 ? "input-error" : ""}`}
                      value={row.closingReading || ""}
                      step="0.01"
                      min="0"
                      style={{ padding: "6px" }}
                      onChange={(e) =>
                        updateNozzle(
                          row.rowId,
                          "closingReading",
                          e.target.value,
                        )
                      }
                    />
                  </div>
                  <div
                    className="field-group"
                    style={{ marginBottom: "8px" }}
                  >
                    <label
                      className="field-label"
                      style={{ fontSize: "0.75rem" }}
                    >
                      Testing (L)
                    </label>
                    <input
                      type="number"
                      className="field-input"
                      value={row.testing || ""}
                      step="0.01"
                      min="0"
                      style={{ padding: "6px" }}
                      onChange={(e) =>
                        updateNozzle(row.rowId, "testing", e.target.value)
                      }
                    />
                  </div>
                </div>
                {Number(row.closingReading) < Number(row.openingReading) && Number(row.closingReading) > 0 && (
                  <div style={{ color: "#ef4444", fontSize: "0.75rem", marginTop: "-4px", marginBottom: "6px" }}>
                    Closing reading cannot be less than opening reading
                  </div>
                )}
                {Number(row.testing) > (Number(row.closingReading) - Number(row.openingReading)) && Number(row.testing) > 0 && (
                  <div style={{ color: "#ef4444", fontSize: "0.75rem", marginTop: "-4px", marginBottom: "6px" }}>
                    Testing cannot exceed dispensed fuel
                  </div>
                )}
                {(Number(row.rate) <= 0 || Boolean(row.rateError)) && (
                  <div style={{ color: "#ef4444", fontSize: "0.75rem", marginTop: "-4px", marginBottom: "6px" }}>
                    {row.rateError || "No valid fuel rate configured. Please contact manager."}
                  </div>
                )}
                <div
                  className="nozzle-sale-summary"
                  style={{
                    display: "flex",
                    justifyContent: "space-between",
                    fontSize: "0.85rem",
                    color: "#e2e8f0",
                    marginTop: "6px",
                  }}
                >
                  <span>
                    Net Sale:{" "}
                    {Math.max(
                      0,
                      (Number(row.closingReading) || 0) -
                        (Number(row.openingReading) || 0) -
                        (Number(row.testing) || 0),
                    ).toFixed(2)}{" "}
                    L (Dispensed:{" "}
                    {Math.max(
                      0,
                      (Number(row.closingReading) || 0) - (Number(row.openingReading) || 0),
                    ).toFixed(2)}{" "}
                    L)
                  </span>
                  <span style={{ fontWeight: "bold" }}>
                    = ₹
                    {(
                      Math.max(0, (Number(row.closingReading) || 0) - (Number(row.openingReading) || 0)) *
                      (Number(row.rate) || 0)
                    ).toLocaleString("en-IN", { minimumFractionDigits: 2, maximumFractionDigits: 2 })}
                  </span>
                </div>
              </div>
            ))}

          {!nozzleLoading && !nozzleError && nozzleRows.length > 0 && (
            <div className="gross-sales-bar" style={{ marginBottom: "24px" }}>
              <span>Gross Sales</span>
              <span className="gross-amount">
                ₹
                {grossSales.toLocaleString("en-IN", {
                  minimumFractionDigits: 2,
                })}
              </span>
            </div>
          )}

          {/* ── SECTION 2: PAYMENT COLLECTIONS ── */}
          {/* Requested Sequence: Petro Card -> Credit Card -> PhonePe -> Cash Deposit (Cash 1) -> Debtors -> Expenses -> Others -> Cash 2 */}
          <h2 className="section-heading" style={{ marginTop: "2rem" }}>
            Payment Collections
          </h2>

          {/* 1. Petro Card */}
          {(isTypeActive("PETROCARD") || effectivePetroCardTotal > 0 || petroCardDay > 0 || petroCardMorning > 0 || petroCardNight > 0) && (
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px" }}
          >
            <div
              style={{
                display: "flex",
                justifyContent: "space-between",
                alignItems: "center",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
              }}
            >
              <div>
                <h3
                  style={{
                    fontSize: "1rem",
                    fontWeight: "bold",
                    margin: 0,
                  }}
                >
                  Petro Card
                </h3>
                <span style={{ fontSize: "0.8rem", color: "#38bdf8", fontWeight: 600 }}>
                  Total: ₹{effectivePetroCardTotal.toFixed(2)}
                </span>
              </div>
              <label
                style={{
                  display: "flex",
                  alignItems: "center",
                  gap: "6px",
                  fontSize: "0.8rem",
                  color: isManualEnabled("PETROCARD") ? "#38bdf8" : "#94a3b8",
                  cursor: "pointer",
                  userSelect: "none",
                }}
              >
                <input
                  type="checkbox"
                  checked={isManualEnabled("PETROCARD")}
                  onChange={(e) => toggleManualEnabled("PETROCARD", e.target.checked)}
                />
                <span>Manual Entry</span>
              </label>
            </div>

            {shiftType === "B" ? (
              petroCardSlotConf.enableDay === false ? (
                <div style={{ fontSize: "0.8rem", color: "#64748b", fontStyle: "italic", marginBottom: "8px" }}>
                  Day slot disabled by station configuration.
                </div>
              ) : (
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "1.2fr 1fr 1fr",
                    gap: "8px",
                    opacity: isManualEnabled("PETROCARD") ? 1 : 0.6,
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Day (8am - 8pm) (₹)</label>
                    <input
                      type="number"
                      className="field-input"
                      value={petroCardDay || ""}
                      step="0.01"
                      min="0"
                      disabled={!isManualEnabled("PETROCARD")}
                      onChange={(e) => setPetroCardDay(Number(e.target.value))}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">TID</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="TID"
                      value={petroCardTidDay}
                      disabled={!isManualEnabled("PETROCARD")}
                      onChange={(e) => setPetroCardTidDay(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Batch</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Batch"
                      value={petroCardBatchDay}
                      disabled={!isManualEnabled("PETROCARD")}
                      onChange={(e) => setPetroCardBatchDay(e.target.value)}
                    />
                  </div>
                </div>
              )
            ) : isSplitEnabledForType("PETROCARD") ? (
              <>
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "1.2fr 1fr 1fr",
                    gap: "8px",
                    marginBottom: "10px",
                    opacity: isManualEnabled("PETROCARD") ? 1 : 0.6,
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Morning (12am - 8pm) (₹)</label>
                    <input
                      type="number"
                      className="field-input"
                      value={petroCardMorning || ""}
                      step="0.01"
                      min="0"
                      disabled={!isManualEnabled("PETROCARD")}
                      onChange={(e) =>
                        setPetroCardMorning(Number(e.target.value))
                      }
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">TID</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="TID"
                      value={petroCardTidMorning}
                      disabled={!isManualEnabled("PETROCARD")}
                      onChange={(e) => setPetroCardTidMorning(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Batch</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Batch"
                      value={petroCardBatchMorning}
                      disabled={!isManualEnabled("PETROCARD")}
                      onChange={(e) =>
                        setPetroCardBatchMorning(e.target.value)
                      }
                    />
                  </div>
                </div>
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "1.2fr 1fr 1fr",
                    gap: "8px",
                    opacity: isManualEnabled("PETROCARD") ? 1 : 0.6,
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Night (8pm - 12am) (₹)</label>
                    <input
                      type="number"
                      className="field-input"
                      value={petroCardNight || ""}
                      step="0.01"
                      min="0"
                      disabled={!isManualEnabled("PETROCARD")}
                      onChange={(e) =>
                        setPetroCardNight(Number(e.target.value))
                      }
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">TID</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="TID"
                      value={petroCardTidNight}
                      disabled={!isManualEnabled("PETROCARD")}
                      onChange={(e) => setPetroCardTidNight(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Batch</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Batch"
                      value={petroCardBatchNight}
                      disabled={!isManualEnabled("PETROCARD")}
                      onChange={(e) => setPetroCardBatchNight(e.target.value)}
                    />
                  </div>
                </div>
              </>
            ) : (
              <div
                style={{
                  display: "grid",
                  gridTemplateColumns: "1.2fr 1fr 1fr",
                  gap: "8px",
                  opacity: isManualEnabled("PETROCARD") ? 1 : 0.6,
                }}
              >
                <div className="field-group">
                  <label className="field-label">Amount (₹)</label>
                  <input
                    type="number"
                    className="field-input"
                    value={petroCardMorning || ""}
                    step="0.01"
                    min="0"
                    disabled={!isManualEnabled("PETROCARD")}
                    onChange={(e) => setPetroCardMorning(Number(e.target.value))}
                  />
                </div>
                <div className="field-group">
                  <label className="field-label">TID</label>
                  <input
                    type="text"
                    className="field-input"
                    placeholder="TID"
                    value={petroCardTidMorning}
                    disabled={!isManualEnabled("PETROCARD")}
                    onChange={(e) => setPetroCardTidMorning(e.target.value)}
                  />
                </div>
                <div className="field-group">
                  <label className="field-label">Batch</label>
                  <input
                    type="text"
                    className="field-input"
                    placeholder="Batch"
                    value={petroCardBatchMorning}
                    disabled={!isManualEnabled("PETROCARD")}
                    onChange={(e) => setPetroCardBatchMorning(e.target.value)}
                  />
                </div>
              </div>
            )}
          </div>
          )}

          {/* 2. Credit Card / Pine Labs Card */}
          {((isPineLabsActive && isPineLabsTidEnabled) || (isPineLabsTidEnabled && (effectiveCreditCardTotal > 0 || creditCardDay > 0 || creditCardMorning > 0 || creditCardNight > 0))) && (
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px" }}
          >
            <div
              style={{
                display: "flex",
                justifyContent: "space-between",
                alignItems: "center",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
              }}
            >
              <div>
                <h3
                  style={{
                    fontSize: "1rem",
                    fontWeight: "bold",
                    margin: 0,
                  }}
                >
                  {pineLabsDisplayName}
                </h3>
                <span style={{ fontSize: "0.8rem", color: "#38bdf8", fontWeight: 600 }}>
                  Total: ₹{effectiveCreditCardTotal.toFixed(2)}
                </span>
              </div>
              <label
                style={{
                  display: "flex",
                  alignItems: "center",
                  gap: "6px",
                  fontSize: "0.8rem",
                  color: isManualEnabled("CREDIT_CARD") ? "#38bdf8" : "#94a3b8",
                  cursor: "pointer",
                  userSelect: "none",
                }}
              >
                <input
                  type="checkbox"
                  checked={isManualEnabled("CREDIT_CARD")}
                  onChange={(e) => toggleManualEnabled("CREDIT_CARD", e.target.checked)}
                />
                <span>Manual Entry</span>
              </label>
            </div>

            {shiftType === "B" ? (
              creditCardSlotConf.enableDay === false ? (
                <div style={{ fontSize: "0.8rem", color: "#64748b", fontStyle: "italic", marginBottom: "8px" }}>
                  Day slot disabled by station configuration.
                </div>
              ) : (
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "1.2fr 1fr 1fr",
                    gap: "8px",
                    opacity: isManualEnabled("CREDIT_CARD") ? 1 : 0.6,
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Day (8am - 8pm) (₹)</label>
                    <input
                      type="number"
                      className="field-input"
                      value={creditCardDay || ""}
                      step="0.01"
                      min="0"
                      disabled={!isManualEnabled("CREDIT_CARD")}
                      onChange={(e) => setCreditCardDay(Number(e.target.value))}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">TID</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="TID"
                      value={creditCardTidDay}
                      disabled={!isManualEnabled("CREDIT_CARD")}
                      onChange={(e) => setCreditCardTidDay(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Batch</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Batch"
                      value={creditCardBatchDay}
                      disabled={!isManualEnabled("CREDIT_CARD")}
                      onChange={(e) => setCreditCardBatchDay(e.target.value)}
                    />
                  </div>
                </div>
              )
            ) : isSplitEnabledForType("CREDIT_CARD") ? (
              <>
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "1.2fr 1fr 1fr",
                    gap: "8px",
                    marginBottom: "10px",
                    opacity: isManualEnabled("CREDIT_CARD") ? 1 : 0.6,
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Morning (12am - 8pm) (₹)</label>
                    <input
                      type="number"
                      className="field-input"
                      value={creditCardMorning || ""}
                      step="0.01"
                      min="0"
                      disabled={!isManualEnabled("CREDIT_CARD")}
                      onChange={(e) => setCreditCardMorning(Number(e.target.value))}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">TID</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="TID"
                      value={creditCardTidMorning}
                      disabled={!isManualEnabled("CREDIT_CARD")}
                      onChange={(e) => setCreditCardTidMorning(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Batch</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Batch"
                      value={creditCardBatchMorning}
                      disabled={!isManualEnabled("CREDIT_CARD")}
                      onChange={(e) => setCreditCardBatchMorning(e.target.value)}
                    />
                  </div>
                </div>
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "1.2fr 1fr 1fr",
                    gap: "8px",
                    opacity: isManualEnabled("CREDIT_CARD") ? 1 : 0.6,
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Night (8pm - 12am) (₹)</label>
                    <input
                      type="number"
                      className="field-input"
                      value={creditCardNight || ""}
                      step="0.01"
                      min="0"
                      disabled={!isManualEnabled("CREDIT_CARD")}
                      onChange={(e) => setCreditCardNight(Number(e.target.value))}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">TID</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="TID"
                      value={creditCardTidNight}
                      disabled={!isManualEnabled("CREDIT_CARD")}
                      onChange={(e) => setCreditCardTidNight(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Batch</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Batch"
                      value={creditCardBatchNight}
                      disabled={!isManualEnabled("CREDIT_CARD")}
                      onChange={(e) => setCreditCardBatchNight(e.target.value)}
                    />
                  </div>
                </div>
              </>
            ) : (
              <div
                style={{
                  display: "grid",
                  gridTemplateColumns: "1.2fr 1fr 1fr",
                  gap: "8px",
                  opacity: isManualEnabled("CREDIT_CARD") ? 1 : 0.6,
                }}
              >
                <div className="field-group">
                  <label className="field-label">Amount (₹)</label>
                  <input
                    type="number"
                    className="field-input"
                    value={creditCardMorning || ""}
                    step="0.01"
                    min="0"
                    disabled={!isManualEnabled("CREDIT_CARD")}
                    onChange={(e) => setCreditCardMorning(Number(e.target.value))}
                  />
                </div>
                <div className="field-group">
                  <label className="field-label">TID</label>
                  <input
                    type="text"
                    className="field-input"
                    placeholder="TID"
                    value={creditCardTidMorning}
                    disabled={!isManualEnabled("CREDIT_CARD")}
                    onChange={(e) => setCreditCardTidMorning(e.target.value)}
                  />
                </div>
                <div className="field-group">
                  <label className="field-label">Batch</label>
                  <input
                    type="text"
                    className="field-input"
                    placeholder="Batch"
                    value={creditCardBatchMorning}
                    disabled={!isManualEnabled("CREDIT_CARD")}
                    onChange={(e) => setCreditCardBatchMorning(e.target.value)}
                  />
                </div>
              </div>
            )}
          </div>
          )}

          {/* 3. PhonePe */}
          {(isTypeActive("PHONEPE") || effectivePhonePeTotal > 0 || phonePeDay > 0 || phonePeMorning > 0 || phonePeNight > 0) && (
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px" }}
          >
            <div
              style={{
                display: "flex",
                justifyContent: "space-between",
                alignItems: "center",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
              }}
            >
              <div>
                <h3
                  style={{
                    fontSize: "1rem",
                    fontWeight: "bold",
                    margin: 0,
                  }}
                >
                  PhonePe
                </h3>
                <span style={{ fontSize: "0.8rem", color: "#38bdf8", fontWeight: 600 }}>
                  Total: ₹{effectivePhonePeTotal.toFixed(2)}
                </span>
              </div>
              <label
                style={{
                  display: "flex",
                  alignItems: "center",
                  gap: "6px",
                  fontSize: "0.8rem",
                  color: isManualEnabled("PHONEPE") ? "#38bdf8" : "#94a3b8",
                  cursor: "pointer",
                  userSelect: "none",
                }}
              >
                <input
                  type="checkbox"
                  checked={isManualEnabled("PHONEPE")}
                  onChange={(e) => toggleManualEnabled("PHONEPE", e.target.checked)}
                />
                <span>Manual Entry</span>
              </label>
            </div>

            {shiftType === "B" ? (
              phonePeSlotConf.enableDay === false ? (
                <div style={{ fontSize: "0.8rem", color: "#64748b", fontStyle: "italic", marginBottom: "8px" }}>
                  Day slot disabled by station configuration.
                </div>
              ) : (
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: phonePeGridColumns,
                    gap: "8px",
                    opacity: isManualEnabled("PHONEPE") ? 1 : 0.6,
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Day (8am - 8pm) (₹)</label>
                    <input
                      type="number"
                      className="field-input"
                      value={phonePeDay || ""}
                      step="0.01"
                      min="0"
                      disabled={!isManualEnabled("PHONEPE")}
                      onChange={(e) => setPhonePeDay(Number(e.target.value))}
                    />
                  </div>
                  {isPhonePeTidVisible && (
                    <div className="field-group">
                      <label className="field-label">TID</label>
                      <input
                        type="text"
                        className="field-input"
                        placeholder="TID"
                        value={phonePeTidDay}
                        disabled={!isManualEnabled("PHONEPE")}
                        onChange={(e) => setPhonePeTidDay(e.target.value)}
                      />
                    </div>
                  )}
                  {isPhonePeBatchVisible && (
                    <div className="field-group">
                      <label className="field-label">Batch</label>
                      <input
                        type="text"
                        className="field-input"
                        placeholder="Batch"
                        value={phonePeBatchDay}
                        disabled={!isManualEnabled("PHONEPE")}
                        onChange={(e) => setPhonePeBatchDay(e.target.value)}
                      />
                    </div>
                  )}
                </div>
              )
            ) : isSplitEnabledForType("PHONEPE") ? (
              <>
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: phonePeGridColumns,
                    gap: "8px",
                    marginBottom: "10px",
                    opacity: isManualEnabled("PHONEPE") ? 1 : 0.6,
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Morning (12am - 8pm) (₹)</label>
                    <input
                      type="number"
                      className="field-input"
                      value={phonePeMorning || ""}
                      step="0.01"
                      min="0"
                      disabled={!isManualEnabled("PHONEPE")}
                      onChange={(e) =>
                        setPhonePeMorning(Number(e.target.value))
                      }
                    />
                  </div>
                  {isPhonePeTidVisible && (
                    <div className="field-group">
                      <label className="field-label">TID</label>
                      <input
                        type="text"
                        className="field-input"
                        placeholder="TID"
                        value={phonePeTidMorning}
                        disabled={!isManualEnabled("PHONEPE")}
                        onChange={(e) => setPhonePeTidMorning(e.target.value)}
                      />
                    </div>
                  )}
                  {isPhonePeBatchVisible && (
                    <div className="field-group">
                      <label className="field-label">Batch</label>
                      <input
                        type="text"
                        className="field-input"
                        placeholder="Batch"
                        value={phonePeBatchMorning}
                        disabled={!isManualEnabled("PHONEPE")}
                        onChange={(e) => setPhonePeBatchMorning(e.target.value)}
                      />
                    </div>
                  )}
                </div>
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: phonePeGridColumns,
                    gap: "8px",
                    opacity: isManualEnabled("PHONEPE") ? 1 : 0.6,
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Night (8pm - 12am) (₹)</label>
                    <input
                      type="number"
                      className="field-input"
                      value={phonePeNight || ""}
                      step="0.01"
                      min="0"
                      disabled={!isManualEnabled("PHONEPE")}
                      onChange={(e) => setPhonePeNight(Number(e.target.value))}
                    />
                  </div>
                  {isPhonePeTidVisible && (
                    <div className="field-group">
                      <label className="field-label">TID</label>
                      <input
                        type="text"
                        className="field-input"
                        placeholder="TID"
                        value={phonePeTidNight}
                        disabled={!isManualEnabled("PHONEPE")}
                        onChange={(e) => setPhonePeTidNight(e.target.value)}
                      />
                    </div>
                  )}
                  {isPhonePeBatchVisible && (
                    <div className="field-group">
                      <label className="field-label">Batch</label>
                      <input
                        type="text"
                        className="field-input"
                        placeholder="Batch"
                        value={phonePeBatchNight}
                        disabled={!isManualEnabled("PHONEPE")}
                        onChange={(e) => setPhonePeBatchNight(e.target.value)}
                      />
                    </div>
                  )}
                </div>
              </>
            ) : (
              <div
                style={{
                  display: "grid",
                  gridTemplateColumns: phonePeGridColumns,
                  gap: "8px",
                  opacity: isManualEnabled("PHONEPE") ? 1 : 0.6,
                }}
              >
                <div className="field-group">
                  <label className="field-label">Amount (₹)</label>
                  <input
                    type="number"
                    className="field-input"
                    value={phonePeMorning || ""}
                    step="0.01"
                    min="0"
                    disabled={!isManualEnabled("PHONEPE")}
                    onChange={(e) => setPhonePeMorning(Number(e.target.value))}
                  />
                </div>
                {isPhonePeTidVisible && (
                  <div className="field-group">
                    <label className="field-label">TID</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="TID"
                      value={phonePeTidMorning}
                      disabled={!isManualEnabled("PHONEPE")}
                      onChange={(e) => setPhonePeTidMorning(e.target.value)}
                    />
                  </div>
                )}
                {isPhonePeBatchVisible && (
                  <div className="field-group">
                    <label className="field-label">Batch</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Batch"
                      value={phonePeBatchMorning}
                      disabled={!isManualEnabled("PHONEPE")}
                      onChange={(e) => setPhonePeBatchMorning(e.target.value)}
                    />
                  </div>
                )}
              </div>
            )}
          </div>
          )}

          {/* 3b. Cross-DSM QR Code Entry (Independent Card) */}
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px" }}
          >
            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
              <button
                type="button"
                onClick={() => setShowCrossQrSection(!showCrossQrSection)}
                style={{
                  background: "transparent",
                  border: "1px solid rgba(16, 185, 129, 0.4)",
                  borderRadius: "6px",
                  padding: "6px 12px",
                  color: showCrossQrSection ? "#10b981" : "#94a3b8",
                  fontSize: "0.8rem",
                  cursor: "pointer",
                  display: "inline-flex",
                  alignItems: "center",
                  gap: "6px",
                  fontWeight: "500",
                  transition: "all 0.2s ease",
                }}
              >
                <span style={{ fontSize: "0.75rem" }}>{showCrossQrSection ? "▼" : "▶"}</span>
                <span>📱 Paid on another DSM's QR Code?</span>
                {qrPayments.length > 0 && (
                  <span
                    style={{
                      marginLeft: "6px",
                      backgroundColor: "#10b981",
                      color: "#0f172a",
                      borderRadius: "10px",
                      padding: "1px 7px",
                      fontSize: "0.72rem",
                      fontWeight: "bold",
                    }}
                  >
                    {qrPayments.length} Added (₹{qrTotal.toFixed(2)})
                  </span>
                )}
              </button>
              {qrTotal > 0 && (
                <span style={{ fontSize: "0.85rem", color: "#10b981", fontWeight: 600 }}>
                  Total: ₹{qrTotal.toFixed(2)}
                </span>
              )}
            </div>

            {showCrossQrSection && (
              <div
                style={{
                  marginTop: "10px",
                  padding: "12px",
                  backgroundColor: "rgba(16, 185, 129, 0.06)",
                  borderRadius: "8px",
                  border: "1px solid rgba(16, 185, 129, 0.2)",
                }}
              >
                <div
                  style={{
                    display: "flex",
                    justifyContent: "space-between",
                    alignItems: "center",
                    marginBottom: "10px",
                  }}
                >
                  <span
                    style={{
                      fontSize: "0.85rem",
                      fontWeight: "bold",
                      color: "#10b981",
                    }}
                  >
                    📱 Cross-DSM QR Entry
                  </span>
                  <span style={{ fontSize: "0.75rem", color: "#94a3b8" }}>
                    (Record payment received on another DSM's QR)
                  </span>
                </div>

                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "1.2fr 1fr",
                    gap: "8px",
                    marginBottom: "8px",
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Paid on DSM's QR</label>
                    <select
                      className="field-input"
                      value={newQrTargetDsm}
                      onChange={(e) => setNewQrTargetDsm(e.target.value)}
                    >
                      <option value="">-- Select DSM --</option>
                      {dsmUsersList.map((u) => (
                        <option key={u.id} value={u.fullName}>
                          {u.fullName}
                        </option>
                      ))}
                    </select>
                  </div>
                  <div className="field-group">
                    <label className="field-label">Amount (₹)</label>
                    <input
                      type="number"
                      step="0.01"
                      min="0"
                      className="field-input"
                      placeholder="0.00"
                      value={newQrAmount}
                      onChange={(e) => setNewQrAmount(e.target.value)}
                    />
                  </div>
                </div>

                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "1fr 1fr 80px",
                    gap: "8px",
                    marginBottom: "8px",
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">TID (Optional)</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="TID"
                      value={newQrTid}
                      onChange={(e) => setNewQrTid(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Batch (Optional)</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Batch"
                      value={newQrBatch}
                      onChange={(e) => setNewQrBatch(e.target.value)}
                    />
                  </div>
                  <div
                    style={{
                      display: "flex",
                      alignItems: "flex-end",
                    }}
                  >
                    <button
                      type="button"
                      className="btn btn-primary"
                      style={{
                        height: "38px",
                        width: "100%",
                        padding: "0",
                        fontSize: "0.85rem",
                      }}
                      onClick={() => {
                        const amt = parseFloat(newQrAmount);
                        if (!newQrTargetDsm) {
                          alert("Please select the DSM whose QR was scanned.");
                          return;
                        }
                        if (isNaN(amt) || amt <= 0) {
                          alert("Please enter a valid QR payment amount.");
                          return;
                        }
                        setQrPayments((prev) => [
                          ...prev,
                          {
                            targetDsmName: newQrTargetDsm,
                            amount: amt,
                            tid: newQrTid.trim() || undefined,
                            batch: newQrBatch.trim() || undefined,
                            slot: shiftType === "B" ? "Day" : "Morning",
                          },
                        ]);
                        setNewQrTargetDsm("");
                        setNewQrAmount("");
                        setNewQrTid("");
                        setNewQrBatch("");
                      }}
                    >
                      + Add
                    </button>
                  </div>
                </div>

                {/* List of Added QR Payments */}
                {qrPayments.length > 0 && (
                  <div style={{ marginTop: "10px" }}>
                    <table
                      style={{
                        width: "100%",
                        fontSize: "0.8rem",
                        borderCollapse: "collapse",
                      }}
                    >
                      <thead>
                        <tr
                          style={{
                            borderBottom: "1px solid #334155",
                            textAlign: "left",
                            color: "#94a3b8",
                          }}
                        >
                          <th style={{ padding: "4px" }}>DSM QR</th>
                          <th style={{ padding: "4px" }}>Amount</th>
                          <th style={{ padding: "4px" }}>TID/Batch</th>
                          <th style={{ padding: "4px", width: "30px" }}></th>
                        </tr>
                      </thead>
                      <tbody>
                        {qrPayments.map((item, idx) => (
                          <tr
                            key={idx}
                            style={{ borderBottom: "1px solid #1e293b" }}
                          >
                            <td style={{ padding: "6px 4px", fontWeight: "500" }}>
                              {item.targetDsmName}
                            </td>
                            <td
                              style={{
                                padding: "6px 4px",
                                color: "#10b981",
                                fontWeight: "bold",
                              }}
                            >
                              ₹{item.amount.toFixed(2)}
                            </td>
                            <td style={{ padding: "6px 4px", color: "#64748b" }}>
                              {item.tid ? `TID: ${item.tid}` : ""}
                              {item.batch ? ` B:${item.batch}` : ""}
                            </td>
                            <td style={{ padding: "6px 4px" }}>
                              <button
                                type="button"
                                style={{
                                  background: "none",
                                  border: "none",
                                  color: "#ef4444",
                                  cursor: "pointer",
                                  fontSize: "1rem",
                                }}
                                onClick={() =>
                                  setQrPayments((prev) =>
                                    prev.filter((_, i) => i !== idx),
                                  )
                                }
                              >
                                ✕
                              </button>
                            </td>
                          </tr>
                        ))}
                      </tbody>
                    </table>
                    <div
                      style={{
                        textAlign: "right",
                        fontSize: "0.85rem",
                        fontWeight: "bold",
                        color: "#10b981",
                        marginTop: "6px",
                      }}
                    >
                      Cross-DSM Total: ₹{qrTotal.toFixed(2)}
                    </div>
                  </div>
                )}
              </div>
            )}
          </div>

          {/* Manual Collection Amounts (Direct Entry for Active Types without TID or OTP) */}
          {manualOnlyTypes.length > 0 && (
            <div
              className="nozzle-card"
              style={{
                marginBottom: "16px",
                padding: "16px",
                border: "1px solid rgba(245, 158, 11, 0.3)",
                backgroundColor: "rgba(15, 23, 42, 0.6)",
              }}
            >
              <div
                style={{
                  display: "flex",
                  justifyContent: "space-between",
                  alignItems: "center",
                  marginBottom: "12px",
                  borderBottom: "1px solid #334155",
                  paddingBottom: "8px",
                }}
              >
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <CreditCard size={18} color="#f59e0b" />
                  <h3 style={{ fontSize: "1rem", fontWeight: "bold", margin: 0, color: "#f59e0b" }}>
                    Manual Collection Amounts (Direct Entry)
                  </h3>
                </div>
                <span style={{ fontSize: "0.85rem", fontWeight: "bold", color: "#f59e0b" }}>
                  Combined Manual Total: ₹{manualOnlyTypes.reduce((sum, t) => sum + (manualDynamicAmounts[t.code] || 0), 0).toFixed(2)}
                </span>
              </div>
              <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fill, minmax(200px, 1fr))", gap: "12px" }}>
                {manualOnlyTypes.map((t) => {
                  const typeAmt = manualDynamicAmounts[t.code] || 0;
                  return (
                    <div key={t.code} style={{ display: "flex", flexDirection: "column", gap: "4px" }}>
                      <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
                        <label style={{ fontSize: "0.8rem", color: "#94a3b8", fontWeight: 600 }}>
                          {t.displayName}
                        </label>
                        <span style={{ fontSize: "0.78rem", color: typeAmt > 0 ? "#f59e0b" : "#64748b", fontWeight: 600 }}>
                          ₹{typeAmt.toFixed(2)}
                        </span>
                      </div>
                      <input
                        type="number"
                        step="0.01"
                        min="0"
                        className="form-input"
                        placeholder="0.00"
                        value={manualDynamicAmounts[t.code] !== undefined && manualDynamicAmounts[t.code] !== 0 ? manualDynamicAmounts[t.code] : ""}
                        onChange={(e) => {
                          const val = parseFloat(e.target.value) || 0;
                          setManualDynamicAmounts((prev) => ({ ...prev, [t.code]: val }));
                        }}
                        style={{
                          padding: "8px 12px",
                          backgroundColor: "#0f172a",
                          border: "1px solid #334155",
                          borderRadius: "6px",
                          color: "#fff",
                        }}
                      />
                    </div>
                  );
                })}
              </div>
            </div>
          )}

          {/* Collection-Type Live Aggregate Totals (TID + OTP) */}
          {collectionTypeTotals.length > 0 && (
            <div
              className="nozzle-card"
              style={{
                marginBottom: "16px",
                padding: "14px",
                backgroundColor: "rgba(15, 23, 42, 0.6)",
                border: "1px solid rgba(56, 189, 248, 0.3)",
              }}
            >
              <div
                style={{
                  display: "flex",
                  justifyContent: "space-between",
                  alignItems: "center",
                  marginBottom: "8px",
                  borderBottom: "1px solid #334155",
                  paddingBottom: "6px",
                }}
              >
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <TrendingUp size={16} color="#38bdf8" />
                  <span style={{ fontSize: "0.88rem", fontWeight: 700, color: "#38bdf8" }}>
                    Collection-Type Live Totals (TID + OTP)
                  </span>
                </div>
                <span style={{ fontSize: "0.88rem", fontWeight: 700, color: "#10b981" }}>
                  ₹{collectionTypeTotals.reduce((s, c) => s + c.total, 0).toLocaleString("en-IN", { minimumFractionDigits: 2 })}
                </span>
              </div>
              <div style={{ display: "flex", flexDirection: "column", gap: "6px" }}>
                {collectionTypeTotals.map((item) => (
                  <div
                    key={item.code}
                    style={{
                      display: "flex",
                      justifyContent: "space-between",
                      alignItems: "center",
                      fontSize: "0.82rem",
                      padding: "4px 0",
                      borderBottom: "1px dashed rgba(255, 255, 255, 0.08)",
                    }}
                  >
                    <div>
                      <span style={{ fontWeight: 600, color: "#f8fafc" }}>{item.displayName}</span>
                      <span style={{ color: "#64748b", marginLeft: "6px", fontSize: "0.75rem" }}>
                        (TID: ₹{item.tidAmount.toFixed(2)} | Slip: ₹{item.otpAmount.toFixed(2)})
                      </span>
                    </div>
                    <span style={{ fontWeight: 700, color: "#38bdf8" }}>
                      ₹{item.total.toLocaleString("en-IN", { minimumFractionDigits: 2 })}
                    </span>
                  </div>
                ))}
              </div>
            </div>
          )}

          {/* Itemized Card & TID Transactions */}
          {multiTidTransactionsEnabled && eligibleTidTypes.length > 0 && (
            <div
              className="nozzle-card"
              style={{
                marginBottom: "16px",
                padding: "16px",
                border: "1px solid rgba(56, 189, 248, 0.3)",
                backgroundColor: "rgba(15, 23, 42, 0.6)",
              }}
            >
              <div
                style={{
                  display: "flex",
                  justifyContent: "space-between",
                  alignItems: "center",
                  marginBottom: "12px",
                  borderBottom: "1px solid #334155",
                  paddingBottom: "8px",
                }}
              >
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <CreditCard size={18} color="#38bdf8" />
                  <h3 style={{ fontSize: "1rem", fontWeight: "bold", margin: 0, color: "#38bdf8" }}>
                    Itemized Card &amp; TID Transactions
                  </h3>
                </div>
                <span style={{ fontSize: "0.85rem", fontWeight: "bold", color: "#38bdf8" }}>
                  Total: ₹{manualTidTransactions.reduce((sum, t) => sum + (t.amount || 0), 0).toFixed(2)} ({manualTidTransactions.length})
                </span>
              </div>

              {/* Add New TID Transaction Form */}
              <div
                style={{
                  padding: "12px",
                  backgroundColor: "rgba(56, 189, 248, 0.05)",
                  borderRadius: "8px",
                  border: "1px solid rgba(56, 189, 248, 0.15)",
                  marginBottom: "12px",
                }}
              >
                <div style={{ fontSize: "0.8rem", fontWeight: 600, color: "#94a3b8", marginBottom: "8px" }}>
                  Add Itemized TID Transaction
                </div>
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "repeat(auto-fit, minmax(130px, 1fr))",
                    gap: "8px",
                    marginBottom: "8px",
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Collection Method *</label>
                    <select
                      className="field-input"
                      value={newManualTidType || (eligibleTidTypes.length > 0 ? eligibleTidTypes[0].code : "")}
                      onChange={(e) => setNewManualTidType(e.target.value)}
                    >
                      {eligibleTidTypes.map((t) => (
                        <option key={t.code} value={t.code}>
                          {t.displayName}
                        </option>
                      ))}
                    </select>
                  </div>
                  <div className="field-group">
                    <label className="field-label">Slot</label>
                    <select
                      className="field-input"
                      value={newManualSlot}
                      onChange={(e) => setNewManualSlot(e.target.value)}
                    >
                      <option value="Morning">Morning</option>
                      <option value="Day">Day</option>
                      <option value="Night">Night</option>
                      <option value="General">General</option>
                    </select>
                  </div>
                  <div className="field-group">
                    <label className="field-label">Amount (₹) *</label>
                    <input
                      type="number"
                      step="0.01"
                      min="0"
                      className="field-input"
                      placeholder="0.00"
                      value={newManualTidAmount}
                      onChange={(e) => setNewManualTidAmount(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", marginBottom: "4px" }}>
                      <label className="field-label" style={{ margin: 0 }}>TID</label>
                      {availableStationTids.length > 0 && (
                        <button
                          type="button"
                          style={{
                            background: "none",
                            border: "none",
                            color: "#38bdf8",
                            fontSize: "0.72rem",
                            cursor: "pointer",
                            padding: "0 2px",
                            textDecoration: "underline"
                          }}
                          onClick={() => {
                            const next = !isCustomTid;
                            setIsCustomTid(next);
                            if (!next && availableStationTids.length > 0) {
                              setNewManualTid(availableStationTids[0]);
                            } else {
                              setNewManualTid("");
                            }
                          }}
                        >
                          {isCustomTid ? "← Select TID" : "+ Custom TID"}
                        </button>
                      )}
                    </div>
                    {availableStationTids.length > 0 && !isCustomTid ? (
                      <select
                        className="field-input"
                        value={newManualTid}
                        onChange={(e) => {
                          if (e.target.value === "__custom__") {
                            setIsCustomTid(true);
                            setNewManualTid("");
                          } else {
                            setNewManualTid(e.target.value);
                          }
                        }}
                      >
                        <option value="">Select Station TID...</option>
                        {availableStationTids.map((tid) => (
                          <option key={tid} value={tid}>
                            {tid}
                          </option>
                        ))}
                        <option value="__custom__">+ Enter Custom TID...</option>
                      </select>
                    ) : (
                      <input
                        type="text"
                        className="field-input"
                        placeholder="e.g. 5001"
                        value={newManualTid}
                        onChange={(e) => setNewManualTid(e.target.value)}
                      />
                    )}
                  </div>
                  <div className="field-group">
                    <label className="field-label">Batch</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="e.g. 101"
                      value={newManualBatch}
                      onChange={(e) => setNewManualBatch(e.target.value)}
                    />
                  </div>
                </div>
                <div style={{ display: "flex", justifyContent: "flex-end" }}>
                  <button
                    type="button"
                    className="btn btn-primary"
                    style={{
                      height: "36px",
                      padding: "0 16px",
                      fontSize: "0.85rem",
                      display: "inline-flex",
                      alignItems: "center",
                      gap: "6px",
                    }}
                    onClick={() => addManualTidTransaction()}
                  >
                    <Plus size={16} /> Add Transaction
                  </button>
                </div>
              </div>

              {/* Transactions Table / List */}
              {manualTidTransactions.length === 0 ? (
                <div style={{ textAlign: "center", padding: "12px", color: "#64748b", fontSize: "0.85rem", fontStyle: "italic" }}>
                  No itemized TID transactions added yet.
                </div>
              ) : (
                <div style={{ display: "flex", flexDirection: "column", gap: "6px" }}>
                  {manualTidTransactions.map((tx) => (
                    <div
                      key={tx.id}
                      style={{
                        display: "flex",
                        justifyContent: "space-between",
                        alignItems: "center",
                        padding: "8px 12px",
                        backgroundColor: "rgba(30, 41, 59, 0.4)",
                        borderRadius: "6px",
                        border: "1px solid #334155",
                      }}
                    >
                      <div style={{ display: "flex", flexDirection: "column", gap: "2px" }}>
                        <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                          <span style={{ fontWeight: 600, color: "#f8fafc", fontSize: "0.9rem" }}>
                            {eligibleTidTypes.find((t) => t.code === tx.collectionTypeCode)?.displayName || tx.collectionTypeCode}
                          </span>
                          <span
                            style={{
                              fontSize: "0.75rem",
                              backgroundColor: "#334155",
                              color: "#94a3b8",
                              padding: "1px 6px",
                              borderRadius: "3px",
                            }}
                          >
                            {tx.slot}
                          </span>
                        </div>
                        <span style={{ fontSize: "0.75rem", color: "#94a3b8" }}>
                          TID: {tx.tid || "—"} | Batch: {tx.batch || "—"}
                        </span>
                      </div>
                      <div style={{ display: "flex", alignItems: "center", gap: "12px" }}>
                        <span style={{ fontWeight: "bold", color: "#38bdf8", fontSize: "0.95rem" }}>
                          ₹{Number(tx.amount || 0).toFixed(2)}
                        </span>
                        <button
                          type="button"
                          onClick={() => removeManualTidTransaction(tx.id)}
                          style={{
                            background: "transparent",
                            border: "none",
                            color: "#ef4444",
                            cursor: "pointer",
                            padding: "4px",
                            display: "flex",
                            alignItems: "center",
                          }}
                          title="Remove transaction"
                        >
                          <Trash2 size={16} />
                        </button>
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </div>
          )}

          {/* Machine OTP Transactions (Dedicated Itemized Section) */}
          {otpMachineTrackingEnabled && eligibleOtpTypes.length > 0 && (
            <div
              className="nozzle-card"
              style={{
                marginBottom: "16px",
                padding: "16px",
                border: "1px solid rgba(56, 189, 248, 0.3)",
                backgroundColor: "rgba(15, 23, 42, 0.6)",
              }}
            >
              <div
                style={{
                  display: "flex",
                  justifyContent: "space-between",
                  alignItems: "center",
                  marginBottom: "12px",
                  borderBottom: "1px solid #334155",
                  paddingBottom: "8px",
                }}
              >
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <KeyRound size={18} color="#38bdf8" />
                  <h3 style={{ fontSize: "1rem", fontWeight: "bold", margin: 0, color: "#38bdf8" }}>
                    Machine Slip Number Transactions
                  </h3>
                </div>
                <div style={{ display: "flex", alignItems: "center", gap: "10px" }}>
                  {(machineTransactions.length > 0 || debtorEntries.length > 0) && (
                    <button
                      type="button"
                      style={{
                        backgroundColor: "transparent",
                        border: "1px solid #ef4444",
                        color: "#f87171",
                        fontSize: "0.75rem",
                        padding: "3px 8px",
                        borderRadius: "4px",
                        cursor: "pointer",
                        display: "inline-flex",
                        alignItems: "center",
                        gap: "4px",
                      }}
                      onClick={() => setShowClearDraftModal(true)}
                    >
                      <Trash2 size={13} />
                      Clear Draft
                    </button>
                  )}
                  <span style={{ fontSize: "0.85rem", fontWeight: "bold", color: "#38bdf8" }}>
                    Total: ₹{machineTransactions.reduce((sum, t) => sum + (t.amount || 0), 0).toFixed(2)} ({machineTransactions.length})
                  </span>
                </div>
              </div>

              {/* Add New Transaction Form */}
              <div
                style={{
                  padding: "12px",
                  backgroundColor: "rgba(56, 189, 248, 0.05)",
                  borderRadius: "8px",
                  border: "1px solid rgba(56, 189, 248, 0.15)",
                  marginBottom: "12px",
                }}
              >
                <div style={{ fontSize: "0.8rem", fontWeight: 600, color: "#94a3b8", marginBottom: "8px" }}>
                  Add Machine Swipe (Eligible: TID &amp; Batch Configured Methods)
                </div>
                <div
                  style={{
                    display: "grid",
                    gridTemplateColumns: "repeat(auto-fit, minmax(130px, 1fr))",
                    gap: "8px",
                    marginBottom: "8px",
                  }}
                >
                  <div className="field-group">
                    <label className="field-label">Collection Method *</label>
                    <select
                      className="field-input"
                      value={newTxType || (eligibleOtpTypes.length > 0 ? eligibleOtpTypes[0].code : "")}
                      onChange={(e) => setNewTxType(e.target.value)}
                    >
                      {eligibleOtpTypes.length === 0 ? (
                        <option value="">No eligible methods (TID &amp; Batch required)</option>
                      ) : (
                        eligibleOtpTypes.map((t) => (
                          <option key={t.code} value={t.code}>
                            {t.displayName}
                          </option>
                        ))
                      )}
                    </select>
                  </div>
                  <div className="field-group">
                    <label className="field-label">Slot</label>
                    <select
                      className="field-input"
                      value={newTxSlot}
                      onChange={(e) => setNewTxSlot(e.target.value)}
                    >
                      <option value="Morning">Morning</option>
                      <option value="Day">Day</option>
                      <option value="Night">Night</option>
                      <option value="General">General</option>
                    </select>
                  </div>
                  <div className="field-group">
                    <label className="field-label">TID</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Optional TID"
                      value={newTxTid}
                      onChange={(e) => setNewTxTid(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Amount (₹) *</label>
                    <input
                      type="number"
                      step="0.01"
                      min="0"
                      className="field-input"
                      placeholder="0.00"
                      value={newTxAmount}
                      onChange={(e) => setNewTxAmount(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Slip Number *</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="e.g. 4921"
                      value={newTxOtp}
                      onChange={(e) => setNewTxOtp(e.target.value)}
                    />
                  </div>
                </div>
                <div style={{ display: "flex", justifyContent: "flex-end" }}>
                  <button
                    type="button"
                    className="btn btn-primary"
                    style={{
                      height: "36px",
                      padding: "0 16px",
                      fontSize: "0.85rem",
                      display: "inline-flex",
                      alignItems: "center",
                      gap: "6px",
                    }}
                    onClick={() => addMachineTransaction()}
                  >
                    <Plus size={16} /> Add Swipe
                  </button>
                </div>
              </div>

              {/* Transactions Table / List */}
              {machineTransactions.length === 0 ? (
                <div style={{ textAlign: "center", padding: "12px", color: "#64748b", fontSize: "0.85rem", fontStyle: "italic" }}>
                  No itemized Slip Number swipes added yet.
                </div>
              ) : (
                <div style={{ overflowX: "auto" }}>
                  <table style={{ width: "100%", fontSize: "0.82rem", borderCollapse: "collapse" }}>
                    <thead>
                      <tr style={{ borderBottom: "1px solid #334155", color: "#94a3b8", textAlign: "left" }}>
                        <th style={{ padding: "6px 8px" }}>Method</th>
                        <th style={{ padding: "6px 8px" }}>Slot</th>
                        <th style={{ padding: "6px 8px" }}>TID</th>
                        <th style={{ padding: "6px 8px" }}>Amount (₹)</th>
                        <th style={{ padding: "6px 8px" }}>Slip No.</th>
                        <th style={{ padding: "6px 8px", width: "40px" }}></th>
                      </tr>
                    </thead>
                    <tbody>
                      {machineTransactions.map((tx) => (
                        <tr key={tx.id} style={{ borderBottom: "1px solid #1e293b" }}>
                          <td style={{ padding: "6px 8px", fontWeight: 600 }}>{eligibleOtpTypes.find((t) => t.code === tx.collectionTypeCode)?.displayName || tx.collectionTypeCode}</td>
                          <td style={{ padding: "6px 8px", color: "#94a3b8" }}>{tx.slot}</td>
                          <td style={{ padding: "6px 8px", color: tx.tid ? "#94a3b8" : "#64748b", fontFamily: "monospace" }}>{tx.tid || "—"}</td>
                          <td style={{ padding: "6px 8px", color: "#38bdf8", fontWeight: 600 }}>₹{tx.amount.toFixed(2)}</td>
                          <td style={{ padding: "6px 8px" }}>
                            <span style={{ backgroundColor: "rgba(56, 189, 248, 0.15)", color: "#38bdf8", padding: "2px 6px", borderRadius: "4px", fontSize: "0.75rem", fontFamily: "monospace" }}>
                              {tx.otp}
                            </span>
                          </td>
                          <td style={{ padding: "6px 8px", textAlign: "right" }}>
                            <button
                              type="button"
                              onClick={() => removeMachineTransaction(tx.id)}
                              style={{
                                background: "transparent",
                                border: "none",
                                color: "#ef4444",
                                cursor: "pointer",
                                padding: "4px",
                                display: "inline-flex",
                                alignItems: "center",
                              }}
                              title="Delete swipe"
                            >
                              <Trash2 size={15} />
                            </button>
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </div>
          )}

          {/* 4. Cash Deposit (Cash 1) */}
          {cash1Enabled && (
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px" }}
          >
            <h3
              style={{
                fontSize: "1rem",
                fontWeight: "bold",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
              }}
            >
              Cash 1
            </h3>
            {cash1DenominationsEnabled ? (
              <div style={{ marginBottom: "8px" }}>
                <div style={{ fontSize: "0.85rem", color: "#94a3b8", marginBottom: "8px" }}>
                  Enter note count for Cash 1 (₹500, ₹200, ₹100):
                </div>
                <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr 1fr", gap: "8px" }}>
                  <div className="field-group">
                    <label className="field-label">₹500 Notes</label>
                    <input
                      type="number"
                      min="0"
                      className="field-input"
                      placeholder="Count"
                      value={cash1Denom500 || ""}
                      onChange={(e) => setCash1Denom500(Math.max(0, parseInt(e.target.value) || 0))}
                    />
                    <span style={{ fontSize: "0.75rem", color: "#64748b", marginTop: "2px" }}>
                      = ₹{(cash1Denom500 * 500).toLocaleString("en-IN")}
                    </span>
                  </div>
                  <div className="field-group">
                    <label className="field-label">₹200 Notes</label>
                    <input
                      type="number"
                      min="0"
                      className="field-input"
                      placeholder="Count"
                      value={cash1Denom200 || ""}
                      onChange={(e) => setCash1Denom200(Math.max(0, parseInt(e.target.value) || 0))}
                    />
                    <span style={{ fontSize: "0.75rem", color: "#64748b", marginTop: "2px" }}>
                      = ₹{(cash1Denom200 * 200).toLocaleString("en-IN")}
                    </span>
                  </div>
                  <div className="field-group">
                    <label className="field-label">₹100 Notes</label>
                    <input
                      type="number"
                      min="0"
                      className="field-input"
                      placeholder="Count"
                      value={cash1Denom100 || ""}
                      onChange={(e) => setCash1Denom100(Math.max(0, parseInt(e.target.value) || 0))}
                    />
                    <span style={{ fontSize: "0.75rem", color: "#64748b", marginTop: "2px" }}>
                      = ₹{(cash1Denom100 * 100).toLocaleString("en-IN")}
                    </span>
                  </div>
                </div>
              </div>
            ) : (
              <div className="field-group" style={{ marginBottom: "8px" }}>
                <label className="field-label">Total Cash 1 Amount (₹)</label>
                <input
                  type="number"
                  step="0.01"
                  min="0"
                  className="field-input"
                  placeholder="Enter Cash 1 Amount (₹)"
                  value={cash1Amount || ""}
                  onChange={(e) => setCash1Amount(Math.max(0, parseFloat(e.target.value) || 0))}
                />
              </div>
            )}
            <div
              style={{
                display: "flex",
                justifyContent: "space-between",
                borderTop: "1px solid #334155",
                paddingTop: "10px",
                marginTop: "10px",
                fontSize: "1rem",
                fontWeight: "bold",
                color: "#10b981",
              }}
            >
              <span>Total Cash 1:</span>
              <span>
                ₹
                {cashDeposit.toLocaleString("en-IN", {
                  minimumFractionDigits: 2,
                })}
              </span>
            </div>
          </div>
          )}

          {/* 5. Debtors Register */}
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px" }}
          >
            <div
              style={{
                display: "flex",
                justifyContent: "space-between",
                alignItems: "center",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
              }}
            >
              <h3
                style={{
                  fontSize: "1rem",
                  fontWeight: "bold",
                  margin: 0,
                }}
              >
                Debtors Register (Credit Sales)
              </h3>
              {(debtorEntries.length > 0 || machineTransactions.length > 0) && (
                <button
                  type="button"
                  style={{
                    backgroundColor: "transparent",
                    border: "1px solid #ef4444",
                    color: "#f87171",
                    fontSize: "0.75rem",
                    padding: "3px 8px",
                    borderRadius: "4px",
                    cursor: "pointer",
                    display: "inline-flex",
                    alignItems: "center",
                    gap: "4px",
                  }}
                  onClick={() => setShowClearDraftModal(true)}
                >
                  <Trash2 size={13} />
                  Clear Collections Draft
                </button>
              )}
            </div>
            {clearDraftNotice && (
              <div
                style={{
                  padding: "8px 12px",
                  borderRadius: "4px",
                  backgroundColor: "rgba(16, 185, 129, 0.15)",
                  border: "1px solid #10b981",
                  color: "#6ee7b7",
                  fontSize: "0.85rem",
                  marginBottom: "12px",
                  display: "flex",
                  alignItems: "center",
                  gap: "6px",
                }}
              >
                <CheckCircle2 size={16} />
                <span>{clearDraftNotice}</span>
              </div>
            )}
            <div className="field-row-2">
              <div className="field-group">
                <label className="field-label">Debtor Name</label>
                <select
                  className="field-input"
                  value={selectedCreditorId}
                  onChange={(e) => {
                    const val = e.target.value;
                    setSelectedCreditorId(val);
                    const c = creditorList.find((x) => x.id === val);
                    setNewDebtorName(c ? c.name : "");
                    setNewDebtorVehicle("");
                  }}
                >
                  <option value="">-- Select Debtor --</option>
                  {creditorList.map((c) => (
                    <option key={c.id} value={c.id}>
                      {c.name}
                    </option>
                  ))}
                </select>
              </div>
              <div className="field-group">
                <label className="field-label">Amount (₹)</label>
                <input
                  type="number"
                  step="0.01"
                  className="field-input"
                  placeholder="0.00"
                  value={newDebtorAmount}
                  onChange={(e) => setNewDebtorAmount(e.target.value)}
                />
              </div>
            </div>
            <div
              style={{
                display: "flex",
                alignItems: "center",
                gap: "8px",
                margin: "10px 0 6px 0",
              }}
            >
              <input
                type="checkbox"
                id="custom-vehicle-check-single"
                checked={customVehicle}
                onChange={(e) => {
                  setCustomVehicle(e.target.checked);
                  setNewDebtorVehicle("");
                }}
              />
              <label
                htmlFor="custom-vehicle-check-single"
                style={{
                  fontSize: "0.85rem",
                  fontWeight: "500",
                  color: "#94a3b8",
                  cursor: "pointer",
                }}
              >
                Type custom vehicle number
              </label>
            </div>
            <div className="field-row-2">
              <div className="field-group">
                <label className="field-label">Vehicle No.</label>
                {customVehicle ? (
                  <input
                    type="text"
                    className="field-input"
                    placeholder="MH-12-XX-XXXX"
                    value={newDebtorVehicle}
                    onChange={(e) => setNewDebtorVehicle(e.target.value)}
                  />
                ) : (
                  <select
                    className="field-input"
                    value={newDebtorVehicle}
                    onChange={(e) => setNewDebtorVehicle(e.target.value)}
                    disabled={!selectedCreditorId}
                  >
                    <option value="">-- Select Vehicle --</option>
                    {vehicleList
                      .filter((v) => v.creditorId === selectedCreditorId)
                      .map((v, i) => (
                        <option key={i} value={v.vehicleNumber}>
                          {v.vehicleNumber}
                        </option>
                      ))}
                  </select>
                )}
              </div>
              <div className="field-group">
                <label className="field-label">Slip No.</label>
                <input
                  type="text"
                  className="field-input"
                  placeholder="Slip No."
                  value={newDebtorSlip}
                  onChange={(e) => setNewDebtorSlip(e.target.value)}
                />
              </div>
            </div>
            <button
              type="button"
              className="btn-outline"
              style={{ marginTop: "12px", width: "100%", padding: "8px" }}
              onClick={() => {
                if (
                  !newDebtorName ||
                  !newDebtorAmount ||
                  Number(newDebtorAmount) <= 0
                )
                  return;

                const time = new Date().toLocaleTimeString("en-US", {
                  hour12: false,
                  hour: "2-digit",
                  minute: "2-digit",
                });
                setDebtorEntries((prev) => [
                  ...prev,
                  {
                    debtorName: newDebtorName,
                    amount: Number(newDebtorAmount),
                    vehicleNumber: newDebtorVehicle,
                    slipNumber: newDebtorSlip,
                    time,
                  },
                ]);

                setNewDebtorAmount("");
                setNewDebtorVehicle("");
                setNewDebtorSlip("");
                setSelectedCreditorId("");
                setNewDebtorName("");
                setCustomVehicle(false);
              }}
            >
              + Add Debtor Entry
            </button>
            {debtorEntries.length > 0 && (
              <div
                className="debtor-entry-list"
                style={{ marginTop: "16px" }}
              >
                {debtorEntries.map((item, idx) => (
                  <div
                    key={idx}
                    style={{
                      display: "flex",
                      justifyContent: "space-between",
                      alignItems: "center",
                      background: "#0f172a",
                      padding: "8px 12px",
                      borderRadius: "4px",
                      marginBottom: "4px",
                      fontSize: "0.85rem",
                    }}
                  >
                    <div>
                      <strong>{item.debtorName}</strong>: ₹
                      {item.amount.toFixed(2)} <br />
                      <span style={{ color: "#94a3b8" }}>
                        Veh: {item.vehicleNumber || "N/A"} | Slip:{" "}
                        {item.slipNumber || "N/A"} | Time: {item.time}
                      </span>
                    </div>
                    <button
                      type="button"
                      style={{
                        color: "#ef4444",
                        background: "none",
                        border: "none",
                        cursor: "pointer",
                        fontWeight: "bold",
                      }}
                      onClick={() => {
                        setDebtorEntries((prev) =>
                          prev.filter((_, i) => i !== idx),
                        );
                      }}
                    >
                      Delete
                    </button>
                  </div>
                ))}
              </div>
            )}
          </div>

          {/* Debtor Repayments (Collections / Recoveries) */}
          {debtorRepaymentEnabled && (
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px", border: "1px solid #10b981" }}
          >
            <div
              style={{
                display: "flex",
                justifyContent: "space-between",
                alignItems: "center",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
              }}
            >
              <h3
                style={{
                  fontSize: "1rem",
                  fontWeight: "bold",
                  margin: 0,
                  color: "#10b981",
                }}
              >
                Debtor Repayments (Recoveries)
              </h3>
              <span style={{ fontSize: "0.85rem", color: "#10b981", fontWeight: "bold" }}>
                Total: ₹{debtorRepayments.reduce((sum, r) => sum + r.amount, 0).toFixed(2)}
              </span>
            </div>

            <div className="field-row-2">
              <div className="field-group">
                <label className="field-label">Debtor Name *</label>
                <select
                  className="field-input"
                  value={newRepaymentDebtor}
                  onChange={(e) => setNewRepaymentDebtor(e.target.value)}
                >
                  <option value="">-- Select Debtor --</option>
                  {creditorList.map((c) => (
                    <option key={c.id} value={c.name}>
                      {c.name}
                    </option>
                  ))}
                </select>
              </div>
              <div className="field-group">
                <label className="field-label">Payment Mode *</label>
                <select
                  className="field-input"
                  value={newRepaymentMode}
                  onChange={(e) => setNewRepaymentMode(e.target.value)}
                >
                  <option value="Cash">Cash</option>
                  <option value="Bank Transfer">Bank Transfer</option>
                  <option value="Cheque">Cheque</option>
                  {(stationConfig?.collectionTypes || [])
                    .filter((ct) => ct.isActive !== false)
                    .map((ct) => (
                      <option key={ct.code} value={ct.displayName || ct.code}>
                        {ct.displayName || ct.code}
                      </option>
                    ))}
                </select>
              </div>
            </div>

            <div className="field-row-2">
              <div className="field-group">
                <label className="field-label">Amount (₹) *</label>
                <input
                  type="number"
                  step="0.01"
                  min="0"
                  className="field-input"
                  placeholder="0.00"
                  value={newRepaymentAmount}
                  onChange={(e) => setNewRepaymentAmount(e.target.value)}
                />
              </div>
              <div className="field-group">
                <label className="field-label">DSM Name (Auto-bound)</label>
                <input
                  type="text"
                  className="field-input"
                  value={profile?.FullName || "DSM"}
                  disabled
                  style={{ opacity: 0.7 }}
                />
              </div>
            </div>

            <div className="field-group" style={{ marginBottom: "12px" }}>
              <label className="field-label">Notes / Cheque / Ref (Optional)</label>
              <input
                type="text"
                className="field-input"
                placeholder="e.g. Chq #123456 or PhonePe Ref"
                value={newRepaymentNotes}
                onChange={(e) => setNewRepaymentNotes(e.target.value)}
              />
            </div>

            <button
              type="button"
              className="btn-outline"
              style={{ marginTop: "4px", width: "100%", padding: "8px", borderColor: "#10b981", color: "#10b981" }}
              onClick={() => {
                const amt = parseFloat(newRepaymentAmount);
                if (!newRepaymentDebtor) {
                  alert("Please select a debtor.");
                  return;
                }
                if (!amt || amt <= 0) {
                  alert("Please enter a valid repayment amount.");
                  return;
                }
                setDebtorRepayments((prev) => [
                  ...prev,
                  {
                    debtorName: newRepaymentDebtor,
                    paymentMode: newRepaymentMode,
                    amount: amt,
                    notes: newRepaymentNotes.trim(),
                    dsmName: profile?.FullName || "DSM",
                  },
                ]);
                setNewRepaymentDebtor("");
                setNewRepaymentAmount("");
                setNewRepaymentNotes("");
              }}
            >
              + Add Debtor Repayment
            </button>

            {debtorRepayments.length > 0 && (
              <div className="debtor-entry-list" style={{ marginTop: "16px" }}>
                {debtorRepayments.map((item, idx) => (
                  <div
                    key={idx}
                    style={{
                      display: "flex",
                      justifyContent: "space-between",
                      alignItems: "center",
                      background: "#0f172a",
                      padding: "8px 12px",
                      borderRadius: "4px",
                      marginBottom: "4px",
                      fontSize: "0.85rem",
                    }}
                  >
                    <div>
                      <strong style={{ color: "#10b981" }}>{item.debtorName}</strong>: ₹{item.amount.toFixed(2)}
                      <div style={{ color: "#94a3b8", fontSize: "0.78rem" }}>
                        Mode: {item.paymentMode} | DSM: {item.dsmName} {item.notes ? `| Ref: ${item.notes}` : ""}
                      </div>
                    </div>
                    <button
                      type="button"
                      style={{
                        color: "#ef4444",
                        background: "none",
                        border: "none",
                        cursor: "pointer",
                        fontWeight: "bold",
                        fontSize: "1rem",
                      }}
                      onClick={() => {
                        setDebtorRepayments((prev) => prev.filter((_, i) => i !== idx));
                      }}
                    >
                      ✕
                    </button>
                  </div>
                ))}
              </div>
            )}
          </div>
          )}

          {/* 6. Expenses */}
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px" }}
          >
            <h3
              style={{
                fontSize: "1rem",
                fontWeight: "bold",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
                display: "flex",
                justifyContent: "space-between",
                alignItems: "center",
              }}
            >
              <span>Expenses / Adjustments</span>
              <span
                style={{
                  fontSize: "0.85rem",
                  fontWeight: "normal",
                  color: "#f87171",
                }}
              >
                Total: ₹{expense.toFixed(2)}
              </span>
            </h3>

            <div className="field-group" style={{ marginBottom: "12px" }}>
              <label className="field-label">Expense Description / Purpose</label>
              <input
                type="text"
                className="field-input"
                placeholder="e.g. Tea / Refreshment, Dinner, Repair"
                value={newExpenseDescription}
                onChange={(e) => setNewExpenseDescription(e.target.value)}
              />
            </div>
            <div className="field-group" style={{ marginBottom: "12px" }}>
              <label className="field-label">Amount (₹)</label>
              <input
                type="number"
                step="0.01"
                min="0"
                className="field-input"
                placeholder="0.00"
                value={newExpenseAmount}
                onChange={(e) => setNewExpenseAmount(e.target.value)}
              />
            </div>

            <button
              type="button"
              className="btn-outline"
              style={{ marginTop: "4px", width: "100%", padding: "8px" }}
              onClick={() => {
                if (
                  !newExpenseDescription.trim() ||
                  !newExpenseAmount ||
                  Number(newExpenseAmount) <= 0
                )
                  return;
                setExpenseEntries((prev) => [
                  ...prev,
                  {
                    description: newExpenseDescription.trim(),
                    amount: Number(newExpenseAmount),
                  },
                ]);
                setNewExpenseDescription("");
                setNewExpenseAmount("");
              }}
            >
              + Add Expense Entry
            </button>

            {expenseEntries.length > 0 && (
              <div
                className="debtor-entry-list"
                style={{ marginTop: "16px" }}
              >
                {expenseEntries.map((item, idx) => (
                  <div
                    key={idx}
                    style={{
                      display: "flex",
                      justifyContent: "space-between",
                      alignItems: "center",
                      background: "#0f172a",
                      padding: "8px 12px",
                      borderRadius: "4px",
                      marginBottom: "4px",
                      fontSize: "0.85rem",
                    }}
                  >
                    <div>
                      <strong style={{ color: "#f87171" }}>
                        ₹{item.amount.toFixed(2)}
                      </strong>{" "}
                      <span>{item.description}</span>
                    </div>
                    <button
                      type="button"
                      style={{
                        background: "transparent",
                        border: "none",
                        color: "#ef4444",
                        cursor: "pointer",
                        fontWeight: "bold",
                        fontSize: "1rem",
                      }}
                      onClick={() =>
                        setExpenseEntries((prev) =>
                          prev.filter((_, i) => i !== idx),
                        )
                      }
                    >
                      ✕
                    </button>
                  </div>
                ))}
              </div>
            )}
          </div>

          {/* 7. Others */}
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px" }}
          >
            <h3
              style={{
                fontSize: "1rem",
                fontWeight: "bold",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
              }}
            >
              Other Collections
            </h3>
            <div className="field-row">
              <div className="field-group" style={{ marginBottom: 0 }}>
                <label className="field-label">
                  Others (Not in Total) (₹)
                </label>
                <input
                  type="number"
                  className="field-input"
                  value={others || ""}
                  step="0.01"
                  min="0"
                  onChange={(e) => setOthers(Number(e.target.value))}
                />
              </div>
            </div>
          </div>

          {/* Collection Reduction (Manual entry mode) */}
          {collectionReductionEnabled && (
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px", border: "1px solid #dc2626" }}
          >
            <h3
              style={{
                fontSize: "1rem",
                fontWeight: "bold",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
                color: "#ef4444",
              }}
            >
              Collection Reduction (Deduction from Total)
            </h3>
            <div className="field-row-2">
              <div className="field-group">
                <label className="field-label">Reduction Amount (₹)</label>
                <input
                  type="number"
                  step="0.01"
                  min="0"
                  className="field-input"
                  placeholder="0.00"
                  value={collectionReduction || ""}
                  onChange={(e) =>
                    setCollectionReduction(Math.max(0, parseFloat(e.target.value) || 0))
                  }
                />
              </div>
              <div className="field-group">
                <label className="field-label">Reduction Remark {collectionReduction > 0 ? "*" : ""}</label>
                <input
                  type="text"
                  className="field-input"
                  placeholder="Required if reduction > 0"
                  value={collectionReductionRemark}
                  onChange={(e) => setCollectionReductionRemark(e.target.value)}
                />
              </div>
            </div>
            {collectionReduction > 0 && (
              <div style={{ fontSize: "0.85rem", color: "#f87171", marginTop: "4px" }}>
                Deduction applied to canonical collections: -₹{collectionReduction.toFixed(2)}
              </div>
            )}
          </div>
          )}

          {/* 8. Cash 2 (Cash in Hand / Denominations) - AT THE END OF COLLECTIONS */}
          {/* ── SECTION 3: PERSONAL LEDGER ── */}
          {stationConfig.features.personalLedgerEnabled !== false && (
            <>
              <h2 className="section-heading" style={{ marginTop: "2rem" }}>
                {personalLedgerName} Ledger
              </h2>

              <div
                className="nozzle-card"
                style={{ marginBottom: "16px", padding: "16px" }}
              >
                <h3
                  style={{
                    fontSize: "1rem",
                    fontWeight: "bold",
                    marginBottom: "12px",
                    borderBottom: "1px solid #334155",
                    paddingBottom: "6px",
                  }}
                >
                  {personalLedgerName}
                </h3>
                <div className="field-row-2">
                  <div className="field-group">
                    <label className="field-label">Person Name</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Enter name"
                      value={newKpName}
                      onChange={(e) => setNewKpName(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Vehicle Number</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Enter vehicle no"
                      value={newKpVehicleNumber}
                      onChange={(e) => setNewKpVehicleNumber(e.target.value)}
                    />
                  </div>
                </div>
                <div className="field-row-2" style={{ marginTop: "12px" }}>
                  <div className="field-group">
                    <label className="field-label">Slip Number</label>
                    <input
                      type="text"
                      className="field-input"
                      placeholder="Enter slip no"
                      value={newKpSlipNumber}
                      onChange={(e) => setNewKpSlipNumber(e.target.value)}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Amount (₹)</label>
                    <input
                      type="number"
                      step="0.01"
                      className="field-input"
                      placeholder="0.00"
                      value={newKpAmount}
                      onChange={(e) => setNewKpAmount(e.target.value)}
                    />
                  </div>
                </div>

                <button
                  type="button"
                  className="btn-outline"
                  style={{ marginTop: "12px", width: "100%", padding: "8px" }}
                  onClick={() => {
                    if (!newKpName.trim() || !newKpAmount || Number(newKpAmount) <= 0)
                      return;
                    setKhandhareEntries((prev) => [
                      ...prev,
                      {
                        name: newKpName,
                        vehicleNumber: newKpVehicleNumber,
                        slipNumber: newKpSlipNumber,
                        amount: Number(newKpAmount),
                      },
                    ]);
                    setNewKpName("");
                    setNewKpVehicleNumber("");
                    setNewKpSlipNumber("");
                    setNewKpAmount("");
                  }}
                >
                  + Add {personalLedgerName} Entry
                </button>

                {khandhareEntries.length > 0 && (
                  <div
                    className="debtor-entry-list"
                    style={{ marginTop: "16px" }}
                  >
                    {khandhareEntries.map((item, idx) => (
                      <div
                        key={idx}
                        style={{
                          display: "flex",
                          justifyContent: "space-between",
                          alignItems: "center",
                          background: "#0f172a",
                          padding: "8px 12px",
                          borderRadius: "4px",
                          marginBottom: "4px",
                          fontSize: "0.85rem",
                        }}
                      >
                        <div>
                          <strong>₹{item.amount.toFixed(2)}</strong>{" "}
                          <span>{item.name}</span>
                          <div style={{ color: "#94a3b8" }}>
                            {item.vehicleNumber && <span>Vehicle: {item.vehicleNumber} | </span>}
                            {item.slipNumber ? `Slip: ${item.slipNumber}` : "No slip number"}
                          </div>
                        </div>
                        <button
                          type="button"
                          style={{
                            color: "#ef4444",
                            background: "none",
                            border: "none",
                            cursor: "pointer",
                            fontWeight: "bold",
                          }}
                          onClick={() => {
                            setKhandhareEntries((prev) =>
                              prev.filter((_, i) => i !== idx),
                            );
                          }}
                        >
                          Delete
                        </button>
                      </div>
                    ))}
                  </div>
                )}
              </div>
            </>
          )}

          {cash2Enabled && (
          <div
            className="nozzle-card"
            style={{ marginBottom: "16px", padding: "16px" }}
          >
            <h3
              style={{
                fontSize: "1rem",
                fontWeight: "bold",
                marginBottom: "12px",
                borderBottom: "1px solid #334155",
                paddingBottom: "6px",
              }}
            >
              Cash 2
            </h3>

            {cash2DenominationsEnabled ? (
            <div
              style={{
                display: "grid",
                gridTemplateColumns: "1fr 1fr 1fr",
                gap: "10px 16px",
                marginBottom: "12px",
              }}
            >
              <div
                style={{ display: "flex", alignItems: "center", gap: "8px" }}
              >
                <span
                  style={{
                    width: "45px",
                    fontWeight: "bold",
                    fontSize: "0.9rem",
                  }}
                >
                  ₹500 x
                </span>
                <input
                  type="number"
                  className="field-input"
                  style={{ padding: "6px" }}
                  value={denom500 || ""}
                  min="0"
                  onChange={(e) =>
                    setDenom500(Math.max(0, parseInt(e.target.value) || 0))
                  }
                />
              </div>
              <div
                style={{ display: "flex", alignItems: "center", gap: "8px" }}
              >
                <span
                  style={{
                    width: "45px",
                    fontWeight: "bold",
                    fontSize: "0.9rem",
                  }}
                >
                  ₹200 x
                </span>
                <input
                  type="number"
                  className="field-input"
                  style={{ padding: "6px" }}
                  value={denom200 || ""}
                  min="0"
                  onChange={(e) =>
                    setDenom200(Math.max(0, parseInt(e.target.value) || 0))
                  }
                />
              </div>
              <div
                style={{ display: "flex", alignItems: "center", gap: "8px" }}
              >
                <span
                  style={{
                    width: "45px",
                    fontWeight: "bold",
                    fontSize: "0.9rem",
                  }}
                >
                  ₹100 x
                </span>
                <input
                  type="number"
                  className="field-input"
                  style={{ padding: "6px" }}
                  value={denom100 || ""}
                  min="0"
                  onChange={(e) =>
                    setDenom100(Math.max(0, parseInt(e.target.value) || 0))
                  }
                />
              </div>
            </div>
            ) : (
              <div className="field-group" style={{ marginBottom: "12px" }}>
                <label className="field-label">Total Cash 2 Amount (₹)</label>
                <input
                  type="number"
                  step="0.01"
                  min="0"
                  className="field-input"
                  placeholder="Enter Cash 2 Amount (₹)"
                  value={cash2ScalarAmount || ""}
                  onChange={(e) => setCash2ScalarAmount(Math.max(0, parseFloat(e.target.value) || 0))}
                />
              </div>
            )}

            <div
              style={{
                display: "flex",
                justifyContent: "space-between",
                borderTop: "1px solid #334155",
                paddingTop: "10px",
                marginTop: "10px",
                fontSize: "1rem",
                fontWeight: "bold",
                color: "#10b981",
              }}
            >
              <span>Total Cash 2:</span>
              <span>
                ₹
                {cash.toLocaleString("en-IN", {
                  minimumFractionDigits: 2,
                })}
              </span>
            </div>
          </div>
          )}

          {/* Cash 3 - Final Cash (Denominations) */}
          {cash3Enabled && (
            <div
              className="nozzle-card"
              style={{ marginBottom: "16px", padding: "16px", border: "1px solid #06b6d4" }}
            >
              <h3
                style={{
                  fontSize: "1rem",
                  fontWeight: "bold",
                  marginBottom: "12px",
                  borderBottom: "1px solid #334155",
                  paddingBottom: "6px",
                  color: "#06b6d4",
                }}
              >
                Cash 3 (Denominations)
              </h3>

              <div
                style={{
                  display: "grid",
                  gridTemplateColumns: "1fr 1fr",
                  gap: "10px 16px",
                  marginBottom: "12px",
                }}
              >
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <span style={{ width: "45px", fontWeight: "bold", fontSize: "0.9rem" }}>₹500 x</span>
                  <input
                    type="number"
                    className="field-input"
                    style={{ padding: "6px" }}
                    value={cash3Denom500 || ""}
                    min="0"
                    onChange={(e) => setCash3Denom500(Math.max(0, parseInt(e.target.value) || 0))}
                  />
                </div>
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <span style={{ width: "45px", fontWeight: "bold", fontSize: "0.9rem" }}>₹200 x</span>
                  <input
                    type="number"
                    className="field-input"
                    style={{ padding: "6px" }}
                    value={cash3Denom200 || ""}
                    min="0"
                    onChange={(e) => setCash3Denom200(Math.max(0, parseInt(e.target.value) || 0))}
                  />
                </div>
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <span style={{ width: "45px", fontWeight: "bold", fontSize: "0.9rem" }}>₹100 x</span>
                  <input
                    type="number"
                    className="field-input"
                    style={{ padding: "6px" }}
                    value={cash3Denom100 || ""}
                    min="0"
                    onChange={(e) => setCash3Denom100(Math.max(0, parseInt(e.target.value) || 0))}
                  />
                </div>
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <span style={{ width: "45px", fontWeight: "bold", fontSize: "0.9rem" }}>₹50 x</span>
                  <input
                    type="number"
                    className="field-input"
                    style={{ padding: "6px" }}
                    value={cash3Denom50 || ""}
                    min="0"
                    onChange={(e) => setCash3Denom50(Math.max(0, parseInt(e.target.value) || 0))}
                  />
                </div>
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <span style={{ width: "45px", fontWeight: "bold", fontSize: "0.9rem" }}>₹20 x</span>
                  <input
                    type="number"
                    className="field-input"
                    style={{ padding: "6px" }}
                    value={cash3Denom20 || ""}
                    min="0"
                    onChange={(e) => setCash3Denom20(Math.max(0, parseInt(e.target.value) || 0))}
                  />
                </div>
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <span style={{ width: "45px", fontWeight: "bold", fontSize: "0.9rem" }}>₹10 x</span>
                  <input
                    type="number"
                    className="field-input"
                    style={{ padding: "6px" }}
                    value={cash3Denom10 || ""}
                    min="0"
                    onChange={(e) => setCash3Denom10(Math.max(0, parseInt(e.target.value) || 0))}
                  />
                </div>
                <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                  <span style={{ width: "45px", fontWeight: "bold", fontSize: "0.9rem" }}>Coins</span>
                  <input
                    type="number"
                    className="field-input"
                    style={{ padding: "6px" }}
                    value={cash3Coins || ""}
                    min="0"
                    onChange={(e) => setCash3Coins(Math.max(0, parseFloat(e.target.value) || 0))}
                  />
                </div>
              </div>

              <div
                style={{
                  display: "flex",
                  justifyContent: "space-between",
                  borderTop: "1px solid #334155",
                  paddingTop: "10px",
                  marginTop: "10px",
                  fontSize: "1rem",
                  fontWeight: "bold",
                  color: "#06b6d4",
                }}
              >
                <span>Total Cash 3:</span>
                <span>
                  ₹
                  {cash3Amount.toLocaleString("en-IN", {
                    minimumFractionDigits: 2,
                  })}
                </span>
              </div>
            </div>
          )}

          {/* ── SECTION 4: OIL & DEF PRODUCT SALES (IF AVAILABLE) ── */}
          {availableProducts.length > 0 && (
            <div
              className="nozzle-card"
              style={{ marginBottom: "16px", padding: "16px" }}
            >
              <h3
                style={{
                  fontSize: "1rem",
                  fontWeight: "bold",
                  marginBottom: "12px",
                  borderBottom: "1px solid #334155",
                  paddingBottom: "6px",
                  display: "flex",
                  justifyContent: "space-between",
                  alignItems: "center",
                }}
              >
                <span>Oil &amp; DEF Product Sales</span>
                {stockSyncing && (
                  <span style={{ fontSize: "0.75rem", color: "#94a3b8", fontWeight: "normal" }}>
                    Refreshing stock...
                  </span>
                )}
              </h3>
              <div
                style={{
                  display: "flex",
                  flexDirection: "column",
                  gap: "12px",
                }}
              >
                {availableProducts.map((p) => {
                  const stock = productStocks[p.id] || 0;
                  const qty = salesQuantities[p.id] || 0;
                  const total = qty * p.defaultSaleRate;

                  return (
                    <div
                      key={p.id}
                      style={{
                        display: "flex",
                        justifyContent: "space-between",
                        alignItems: "center",
                        gap: "8px",
                        borderBottom: "1px solid #1e293b",
                        paddingBottom: "8px",
                      }}
                    >
                      <div style={{ flex: "1" }}>
                        <div
                          style={{ fontWeight: "500", fontSize: "0.9rem" }}
                        >
                          {p.productName}
                        </div>
                        <div
                          style={{ fontSize: "0.75rem", color: "#94a3b8" }}
                        >
                          Price: ₹{p.defaultSaleRate.toFixed(2)} / {p.unit} |
                          Stock:{" "}
                          <span
                            style={{
                              color: stock > 0 ? "#4ade80" : "#f87171",
                              fontWeight: "bold",
                            }}
                          >
                            {stock} {p.unit}
                          </span>
                        </div>
                      </div>
                      <div style={{ width: "100px" }}>
                        <input
                          type="number"
                          min="0"
                          max={stock}
                          step="any"
                          className="field-input"
                          style={{
                            padding: "6px 8px",
                            fontSize: "0.85rem",
                            textAlign: "right",
                          }}
                          placeholder="0"
                          value={salesQuantities[p.id] || ""}
                          onChange={(e) => {
                            const val = parseFloat(e.target.value);
                            const cleanVal = isNaN(val) ? 0 : val;
                            if (cleanVal < 0) return;
                            if (cleanVal > stock) {
                              alert(
                                `Cannot sell more than available stock of ${stock} ${p.unit}.`,
                              );
                              return;
                            }
                            setSalesQuantities((prev) => ({
                              ...prev,
                              [p.id]: cleanVal,
                            }));
                          }}
                        />
                      </div>
                      <div
                        style={{
                          width: "80px",
                          textAlign: "right",
                          fontSize: "0.9rem",
                          fontWeight: "bold",
                        }}
                      >
                        ₹{total.toFixed(2)}
                      </div>
                    </div>
                  );
                })}
              </div>

              <div
                style={{
                  marginTop: "12px",
                  borderTop: "1px dashed #334155",
                  paddingTop: "10px",
                  fontSize: "0.85rem",
                  color: "#94a3b8",
                }}
              >
                <div
                  style={{
                    display: "flex",
                    justifyContent: "space-between",
                    marginBottom: "4px",
                  }}
                >
                  <span>Shift Oil Total:</span>
                  <span>₹{shiftOilTotal.toFixed(2)}</span>
                </div>
                <div
                  style={{
                    display: "flex",
                    justifyContent: "space-between",
                    marginBottom: "4px",
                  }}
                >
                  <span>Shift DEF Total:</span>
                  <span>₹{shiftDefTotal.toFixed(2)}</span>
                </div>
                <div
                  style={{
                    display: "flex",
                    justifyContent: "space-between",
                    fontWeight: "bold",
                    color: "#fff",
                    fontSize: "0.95rem",
                    marginTop: "6px",
                    borderTop: "1px solid #334155",
                    paddingTop: "6px",
                  }}
                >
                  <span>Grand Product Sales:</span>
                  <span>₹{grandProductSales.toFixed(2)}</span>
                </div>
              </div>
            </div>
          )}



          {/* ── SECTION 6: SHIFT SUMMARY & SUBMISSION ── */}
          <h2 className="section-heading" style={{ marginTop: "2rem" }}>
            Shift Summary &amp; Submission
          </h2>

          <div
            className={`mismatch-preview ${Math.abs(mismatch) > 500 ? "mismatch-warn" : "mismatch-ok"}`}
            style={{ marginBottom: "16px" }}
          >
            <div className="mismatch-row">
              <span>Gross Sales (Meter)</span>
              <span>
                ₹
                {grossSales.toLocaleString("en-IN", {
                  minimumFractionDigits: 2,
                })}
              </span>
            </div>
            {totalTesting > 0 && (
              <div className="mismatch-row">
                <span>Less Testing (Non-Sale)</span>
                <span style={{ color: "#38bdf8" }}>
                  -₹
                  {totalTesting.toLocaleString("en-IN", {
                    minimumFractionDigits: 2,
                  })}
                </span>
              </div>
            )}
            <div className="mismatch-row">
              <span style={{ fontWeight: 600 }}>Net Fuel Sales</span>
              <span style={{ fontWeight: 600 }}>
                ₹
                {netFuelSales.toLocaleString("en-IN", {
                  minimumFractionDigits: 2,
                })}
              </span>
            </div>
            {grandProductSales > 0 && (
              <div className="mismatch-row">
                <span>Product Sales (Oil/DEF)</span>
                <span>
                  ₹
                  {grandProductSales.toLocaleString("en-IN", {
                    minimumFractionDigits: 2,
                  })}
                </span>
              </div>
            )}
            {grandProductSales > 0 && (
              <>
                <div className="mismatch-row">
                  <span style={{ color: "#2dd4bf" }}>Oil Total</span>
                  <span style={{ color: "#2dd4bf" }}>
                    ₹
                    {shiftOilTotal.toLocaleString("en-IN", {
                      minimumFractionDigits: 2,
                    })}
                  </span>
                </div>
                <div className="mismatch-row">
                  <span style={{ color: "#2dd4bf" }}>DEF Total</span>
                  <span style={{ color: "#2dd4bf" }}>
                    ₹
                    {shiftDefTotal.toLocaleString("en-IN", {
                      minimumFractionDigits: 2,
                    })}
                  </span>
                </div>
              </>
            )}
            {grandProductSales > 0 && (
              <div className="mismatch-row">
                <span style={{ fontWeight: 600, color: "#f8fafc" }}>Sales Liability</span>
                <span style={{ fontWeight: 600, color: "#f8fafc" }}>
                  ₹
                  {totalSalesLiability.toLocaleString("en-IN", {
                    minimumFractionDigits: 2,
                  })}
                </span>
              </div>
            )}
            {settledDebtorRepaymentsTotal > 0 && (
              <div className="mismatch-row">
                <span style={{ color: "#34d399" }}>
                  Debtor Repayments (Settled in Payments)
                </span>
                <span style={{ color: "#34d399" }}>
                  ₹
                  {settledDebtorRepaymentsTotal.toLocaleString("en-IN", {
                    minimumFractionDigits: 2,
                  })}
                </span>
              </div>
            )}
            {dynamicTotal > 0 && (
              <div className="mismatch-row">
                <span>Dynamic Collections</span>
                <span style={{ color: "#38bdf8" }}>
                  ₹
                  {dynamicTotal.toLocaleString("en-IN", {
                    minimumFractionDigits: 2,
                  })}
                </span>
              </div>
            )}
            {collectionReduction > 0 && (
              <div className="mismatch-row">
                <span style={{ color: "#ef4444" }}>Less: Collection Reduction {collectionReductionRemark ? `(${collectionReductionRemark})` : ""}</span>
                <span style={{ color: "#ef4444" }}>
                  -₹
                  {collectionReduction.toLocaleString("en-IN", {
                    minimumFractionDigits: 2,
                  })}
                </span>
              </div>
            )}
            <div className="mismatch-row">
              <span>Total Collections</span>
              <span>
                ₹
                {totalCollections.toLocaleString("en-IN", {
                  minimumFractionDigits: 2,
                })}
              </span>
            </div>
            <div className="mismatch-row mismatch-total">
              <span>Mismatch</span>
              <span
                className={Math.abs(mismatch) > 500 ? "text-warn" : "text-ok"}
              >
                ₹{mismatch.toFixed(2)}
              </span>
            </div>
          </div>

          <div className="field-group" style={{ marginBottom: "16px" }}>
            <label className="field-label" htmlFor="submission-notes">
              Notes / Remarks (optional)
            </label>
            <textarea
              id="submission-notes"
              className="field-input field-textarea"
              value={notes}
              onChange={(e) => setNotes(e.target.value)}
              placeholder="Any remarks for the manager..."
              rows={3}
            />
          </div>

          {validationErrors.length > 0 && (
            <div
              id="validation-errors-box"
              className="validation-errors"
              style={{ marginBottom: "16px" }}
            >
              <AlertTriangle size={16} />
              <ul>
                {validationErrors.map((e, i) => (
                  <li key={i}>{e}</li>
                ))}
              </ul>
            </div>
          )}

          {storageWarning && (
            <div className="alert-error" role="alert" style={{ marginBottom: "16px", backgroundColor: "rgba(239, 68, 68, 0.15)", borderColor: "#ef4444", color: "#fca5a5" }}>
              <AlertTriangle size={16} />
              <span>{storageWarning}</span>
            </div>
          )}

          {error && (
            <div className="alert-error" role="alert" style={{ marginBottom: "16px" }}>
              <AlertTriangle size={16} />
              <span>{error}</span>
            </div>
          )}

          {!online && (
            <div className="alert-info" style={{ marginBottom: "16px" }}>
              <WifiOff size={16} />
              <span>
                You are offline. This entry will be saved locally and
                submitted when online.
              </span>
            </div>
          )}

          <div className="btn-row" style={{ marginTop: "16px" }}>
            <button
              id="submit-btn"
              className={`btn-primary ${isSubmitting || syncing ? "btn-loading" : ""}`}
              style={{ width: "100%", padding: "14px", fontSize: "1.1rem" }}
              onClick={handleSubmit}
              disabled={isSubmitting || syncing || nozzleLoading || nozzleRows.length === 0}
            >
              {isSubmitting || syncing ? (
                <Loader2 size={20} className="spin" />
              ) : (
                <Send size={20} />
              )}
              {isSubmitting || syncing
                ? "Submitting Shift Entry..."
                : online
                  ? "Submit Shift Entry"
                  : "Save Shift Entry Offline"}
            </button>
          </div>
        </div>

        {showClearDraftModal && (
          <div
            className="modal-overlay"
            style={{
              position: "fixed",
              top: 0,
              left: 0,
              right: 0,
              bottom: 0,
              backgroundColor: "rgba(0,0,0,0.7)",
              display: "flex",
              alignItems: "center",
              justifyContent: "center",
              zIndex: 1000,
              padding: "16px",
            }}
            onClick={() => !isClearingDraft && setShowClearDraftModal(false)}
          >
            <div
              className="modal-content"
              style={{
                backgroundColor: "#1e293b",
                borderRadius: "8px",
                padding: "20px",
                maxWidth: "420px",
                width: "100%",
                boxShadow: "0 20px 25px -5px rgba(0, 0, 0, 0.5)",
                border: "1px solid #334155",
              }}
              onClick={(e) => e.stopPropagation()}
            >
              <div style={{ display: "flex", alignItems: "center", gap: "10px", marginBottom: "14px" }}>
                <div style={{ backgroundColor: "rgba(239, 68, 68, 0.2)", padding: "8px", borderRadius: "50%", color: "#ef4444" }}>
                  <AlertTriangle size={24} />
                </div>
                <h3 style={{ margin: 0, fontSize: "1.1rem", fontWeight: "bold", color: "#f8fafc" }}>
                  Clear Collections Draft?
                </h3>
              </div>
              <p style={{ fontSize: "0.88rem", color: "#cbd5e1", lineHeight: 1.5, marginBottom: "16px" }}>
                This will permanently remove saved <strong>Debtor entries</strong> ({debtorEntries.length}) and <strong>Machine OTP swipes</strong> ({machineTransactions.length}) for this active shift draft.
              </p>
              <p style={{ fontSize: "0.8rem", color: "#94a3b8", marginBottom: "20px" }}>
                Nozzle readings, cash denominations, expenses, and submitted records are preserved.
              </p>
              <div style={{ display: "flex", justifyContent: "flex-end", gap: "10px" }}>
                <button
                  type="button"
                  className="btn btn-secondary"
                  style={{
                    padding: "8px 16px",
                    borderRadius: "6px",
                    border: "1px solid #475569",
                    backgroundColor: "transparent",
                    color: "#cbd5e1",
                    cursor: "pointer",
                  }}
                  disabled={isClearingDraft}
                  onClick={() => setShowClearDraftModal(false)}
                >
                  Cancel
                </button>
                <button
                  type="button"
                  className="btn btn-danger"
                  style={{
                    padding: "8px 16px",
                    borderRadius: "6px",
                    backgroundColor: "#ef4444",
                    color: "#fff",
                    border: "none",
                    fontWeight: "bold",
                    cursor: "pointer",
                    display: "inline-flex",
                    alignItems: "center",
                    gap: "6px",
                  }}
                  disabled={isClearingDraft}
                  onClick={handleConfirmClearCollections}
                >
                  {isClearingDraft ? (
                    <>
                      <Loader2 size={16} className="spin" />
                      Clearing...
                    </>
                  ) : (
                    <>
                      <Trash2 size={16} />
                      Clear Draft
                    </>
                  )}
                </button>
              </div>
            </div>
          </div>
        )}
      </main>
    </div>
  );
}
