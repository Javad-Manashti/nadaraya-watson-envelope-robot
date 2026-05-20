using cAlgo.API;
using cAlgo.API.Internals;
using cAlgo.API.Indicators;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using SysDrawing = System.Drawing;
using System.Drawing.Imaging;

namespace NadarayaWatsonEnvelopeRobot
{
    public enum HTFModeEnum
    {
        Auto,
        Manual
    }

    public enum ExitModeEnum
    {
        EMACrossBack,
        PartialAtEnvelope,
        Both
    }

    public enum StrategyModeEnum
    {
        LegacyTouchEntry,
        CrossRetest,
        AdaptiveRegime
    }

    // v29: Vision Confirmation Engine Mode
    public enum VCEModeEnum
    {
        Off,        // VCE disabled, bot operates as v26
        LogOnly,    // VCE analyzes but doesn't block (calibration mode)
        LiveGate    // VCE can BLOCK entries flagged as high-risk
    }

    // v29: VCE Decision Response
    public enum VCEDecisionEnum
    {
        Allow,              // Entry looks clean, proceed
        Block,              // High whipsaw risk detected, veto entry
        NeedHumanReview     // Uncertain, log for manual review
    }

    // v30: Regime Gate Mode for calibration
    public enum RegimeGateModeEnum
    {
        Off,            // Ignore regime gating entirely (all signals pass)
        Filter,         // Current behavior - regime blocks trades
        LogOnly,        // Log "would block" but execute anyway
        LogPlusVCE      // Log + run VCE on would-block trades for comparison
    }


    public enum RegimeStateEnum
    {
        TrendUp,
        TrendDown,
        Range,
        Transition,
        HighVol
    }

    public enum RetestRequirementEnum
    {
        SmoothOnly,
        EnvelopeOnly,
        Either,
        Both
    }


    public enum ReclaimModeEnum
    {
        SameBar,
        NextBar,
        AnyRecent
    }

    [Flags]
    public enum BlockReasonMask
    {
        None = 0,
        SpreadTooHigh = 1 << 0,
        RegimeNotAllowed = 1 << 1,
        WidthTooTight = 1 << 2,
        SlopeTooWeak = 1 << 3,
        AdxTooLow = 1 << 4,
        HtfMismatch = 1 << 5,
        Cooldown = 1 << 6,
        MaxPositions = 1 << 7,
        StopTooLarge = 1 << 8,
        AtrSpike = 1 << 9,
        RiskZero = 1 << 10
    }

    public sealed class CsvTraceLogger : IDisposable
    {
        private readonly object _lock = new object();
        private StreamWriter _sw;
        private bool _headerWritten;

        public bool Enabled { get; set; }
        public string FilePath { get; }

        public CsvTraceLogger(string filePath, bool enabled)
        {
            FilePath = filePath;
            Enabled = enabled;
        }

        public void Open()
        {
            if (!Enabled) return;

            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            _sw = new StreamWriter(FilePath, append: true, encoding: Encoding.UTF8) { AutoFlush = true };

            var fileInfo = new FileInfo(FilePath);
            if (!_headerWritten && fileInfo.Length == 0)
            {
                WriteHeader();
                _headerWritten = true;
            }
        }

        private void WriteHeader()
        {
            _sw.WriteLine(string.Join(",",
                "ts","symbol","tf","barIndex","event","traceId","positionId",
                "regime","regimeScore","adx","atr","widthPips","widthAtr","slopePipsPerBar","slopeAtrRatioPerBar","htfBias",
                "signalType","dir","setupScore","crossAgeBars","reclaim","touchLower","touchUpper",
                "decision","blockMask","blockReasons","riskPct","stopPips","maxStopPips","volume","spreadPips",
                "entryPrice","slPrice","tpPrice","rNow","mfeR","maeR","barsInTrade",
                "exitReason","closePrice","pnl","note"
            ));
        }

        public void Log(params object[] cols)
        {
            if (!Enabled || _sw == null) return;
            lock (_lock)
            {
                var line = string.Join(",", Array.ConvertAll(cols, Escape));
                _sw.WriteLine(line);
            }
        }

        private static string Escape(object o)
        {
            if (o == null) return "";
            var s = o.ToString();
            if (s.Contains("\"")) s = s.Replace("\"", "\"\"");
            if (s.Contains(",") || s.Contains("\n") || s.Contains("\r"))
                s = $"\"{s}\"";
            return s;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _sw?.Flush();
                _sw?.Dispose();
                _sw = null;
            }
        }
    }

    /// <summary>
    /// Multi-timeframe Nadaraya Watson Envelope Robot v29
    /// Features:
    /// - Automatic HTF selection based on working timeframe
    /// - EMA cross detection
    /// - Envelope-based entry
    /// - Fibonacci-based TP levels with partial closes
    /// - Visual signal display (arrows, SL, TP lines, labels)
    /// - Historical signal backtest visualization
    /// - Compatible with cTrader 5.5
    /// </summary>
    // NadarayaWatsonEnvelopeRobot v30 - Regime Calibration + VCE Outcome Tracking
    // v30 CHANGES:
    // - Added RegimeGateMode: OFF, FILTER, LOG_ONLY, LOG_PLUS_VCE
    // - Single combined log file with EVAL and CLOSE row types
    // - EvalId links entry evaluations to trade outcomes
    // - Tracks RegimeWouldBlock + VCE decisions + ActualResult (WIN/LOSS/BE)
    // - Relaxed default filters for calibration testing
    // - Enhanced VCE prompts with 5-factor scoring
    // - Security fix: API key not hardcoded
    // 
    // REGIME GATE MODES:
    //   OFF        - Ignore regime gating entirely
    //   FILTER     - Current behavior (blocks trades)
    //   LOG_ONLY   - Log "would block" but execute anyway
    //   LOG_PLUS_VCE - Log + run VCE on would-block trades
    //
    // VCE MODES (unchanged):
    //   OFF       - VCE disabled
    //   LOG_ONLY  - VCE analyzes but doesn't block
    //   LIVE_GATE - VCE can BLOCK entries
    //
    // v25 Features retained: Trend Quality Score, Chop Lock, Regime-Based Exits, MFE/MAE tracking
[Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.FullAccess)]
    public class NadarayaWatsonEnvelopeRobot_v30 : Robot
    {
        #region Parameters

        // === General ===
        [Parameter("Bot Label", DefaultValue = "NWEnvelopeBot", Group = "General")]
        public string BotLabel { get; set; }

        // === Nadaraya Watson Parameters ===
        [Parameter("Bandwidth", DefaultValue = 4, MinValue = 1, Group = "Nadaraya Watson")]
        public int Bandwidth { get; set; }

        [Parameter("Multiplier (Envelope)", DefaultValue = 1.5, MinValue = 0, Group = "Nadaraya Watson")]
        public double Multiplier { get; set; }

        [Parameter("Slope Confirm Bars", DefaultValue = 3, MinValue = 1, Group = "Nadaraya Watson")]
        public int SlopeConfirmBars { get; set; }

        // === EMA Parameters ===
        [Parameter("EMA Period", DefaultValue = 4, MinValue = 1, Group = "EMA")]
        public int EmaPeriod { get; set; }

        [Parameter("EMA Source", DefaultValue = "Close", Group = "EMA")]
        public DataSeries EmaSource { get; set; }

        [Parameter("EMA Cross Lookback (bars)", DefaultValue = 5, MinValue = 1, MaxValue = 50, Group = "EMA")]
        public int EmaCrossLookback { get; set; }


        // === Strategy Mode (Entry Engine) ===
        [Parameter("Strategy Mode", DefaultValue = StrategyModeEnum.AdaptiveRegime, Group = "Strategy")]
        public StrategyModeEnum StrategyMode { get; set; }

        // === Cross + Retest (Option A) Parameters ===
        [Parameter("Cross Monitor Bars", DefaultValue = 20, MinValue = 1, MaxValue = 200, Group = "Strategy")]
        public int CrossMonitorBars { get; set; }

        [Parameter("Retest Requirement", DefaultValue = RetestRequirementEnum.SmoothOnly, Group = "Strategy")]
        public RetestRequirementEnum RetestRequirement { get; set; }

        [Parameter("Retest Smooth Buffer (pips)", DefaultValue = 0.0, MinValue = 0, Group = "Strategy")]
        public double RetestSmoothBufferPips { get; set; }

        [Parameter("Retest Envelope Proximity %", DefaultValue = 0.30, MinValue = 0.0, MaxValue = 1.0, Group = "Strategy")]
        public double RetestEnvelopeProximityPct { get; set; }

        [Parameter("Entry Close Buffer (pips)", DefaultValue = 0.0, MinValue = 0, Group = "Strategy")]
        public double EntryCloseBufferPips { get; set; }

        [Parameter("Require Entry Candle Direction", DefaultValue = false, Group = "Strategy")]
        public bool RequireEntryCandleDirection { get; set; }

        // === Multi-Timeframe Parameters ===
        [Parameter("Enable HTF Filter", DefaultValue = false, Group = "Multi-Timeframe")]
        public bool EnableHTFFilter { get; set; }

        [Parameter("HTF Mode", DefaultValue = HTFModeEnum.Auto, Group = "Multi-Timeframe")]
        public HTFModeEnum HTFMode { get; set; }

        [Parameter("Manual HTF", DefaultValue = "H4", Group = "Multi-Timeframe")]
        public string ManualHTF { get; set; }

        // === Timeframe Settings ===
        [Parameter("Timeframe", DefaultValue = "Current", Group = "Timeframe Settings")]
        public string TimeframeParam { get; set; }

        // === Trading Parameters ===
        [Parameter("Total Order Amount (Lots)", DefaultValue = 0.06, MinValue = 0.01, Group = "Trading")]
        public double OrderAmount { get; set; }

        [Parameter("TP/SL Ratio", DefaultValue = 1.0, MinValue = 0.1, Group = "Trading")]
        public double TpSlRatio { get; set; }

        [Parameter("Max Trades", DefaultValue = 10000, MinValue = 1, Group = "Trading")]
        public int MaxTrades { get; set; }

        [Parameter("Use Dynamic SL (ATR)", DefaultValue = true, Group = "Trading")]
        public bool UseDynamicSL { get; set; }

        [Parameter("ATR Period", DefaultValue = 14, MinValue = 1, Group = "Trading")]
        public int AtrPeriod { get; set; }

        [Parameter("ATR Multiplier", DefaultValue = 1.5, MinValue = 0.1, Group = "Trading")]
        public double AtrMultiplier { get; set; }

        // === Fibonacci Levels ===
        [Parameter("Fib Level 1", DefaultValue = 0.618, Group = "Fibonacci Levels")]
        public double Fib1 { get; set; }

        [Parameter("Fib Level 2", DefaultValue = 1.0, Group = "Fibonacci Levels")]
        public double Fib2 { get; set; }

        [Parameter("Fib Level 3", DefaultValue = 1.618, Group = "Fibonacci Levels")]
        public double Fib3 { get; set; }

        [Parameter("Fib Level 4", DefaultValue = 2.618, Group = "Fibonacci Levels")]
        public double Fib4 { get; set; }

        [Parameter("Fib Level 5", DefaultValue = 4.236, Group = "Fibonacci Levels")]
        public double Fib5 { get; set; }

        [Parameter("Fib Level 6", DefaultValue = 6.854, Group = "Fibonacci Levels")]
        public double Fib6 { get; set; }

        [Parameter("Number of Sub-Orders", DefaultValue = 6, MinValue = 3, MaxValue = 6, Group = "Fibonacci Levels")]
        public int SubOrders { get; set; }

        // === Exit Strategy Parameters ===
        [Parameter("Exit Mode", DefaultValue = ExitModeEnum.Both, Group = "Exit Strategy")]
        public ExitModeEnum ExitMode { get; set; }

        // === Display Parameters ===
        [Parameter("Show Indicators", DefaultValue = true, Group = "Display")]
        public bool ShowIndicators { get; set; }

        [Parameter("Show Signals", DefaultValue = true, Group = "Display")]
        public bool ShowSignals { get; set; }

        [Parameter("Show Historical Signals", DefaultValue = true, Group = "Display")]
        public bool ShowHistoricalSignals { get; set; }

        [Parameter("Historical Bars to Show", DefaultValue = 0, MinValue = 0, Group = "Display")]
        public int HistoricalBars { get; set; }

        // === Logging Parameters ===
        [Parameter("Enable CSV Logging", DefaultValue = true, Group = "Logging")]
        public bool EnableCSVLog { get; set; }

        [Parameter("Log Folder Path", DefaultValue = @"D:\HNE-bot-log", Group = "Logging")]
        public string LogFolder { get; set; }

        [Parameter("Snapshot Interval (min)", DefaultValue = 30, Group = "Logging")]
        public int SnapshotInterval { get; set; }

        [Parameter("Screenshot Move (pips)", DefaultValue = 20, Group = "Logging")]
        public double ScreenshotMovePips { get; set; }


[Parameter("Enable Backtest CSV Logging", DefaultValue = true, Group = "Logging")]
public bool EnableBacktestLogging { get; set; }

[Parameter("Enable Decision Log (per bar)", DefaultValue = true, Group = "Logging")]
public bool EnableDecisionLog { get; set; }

[Parameter("Decision Log Interval (bars)", DefaultValue = 1, MinValue = 1, Group = "Logging")]
public int DecisionLogIntervalBars { get; set; }

[Parameter("Run Tag", DefaultValue = "", Group = "Logging")]
public string RunTag { get; set; }

        // === Trading Control ===
        [Parameter("Enable Live Trading", DefaultValue = true, Group = "Trading Control")]
        public bool EnableLive { get; set; }



// === Entry Filters ===
[Parameter("Enable Entry Filters", DefaultValue = true, Group = "Entry Filters")]
public bool EnableEntryFilters { get; set; }

[Parameter("Min Envelope Width (pips)", DefaultValue = 30, MinValue = 0, Group = "Entry Filters")]
public double MinEnvelopeWidthPips { get; set; }

[Parameter("Max Spread (pips)", DefaultValue = 3.0, MinValue = 0, Group = "Entry Filters")]
public double MaxSpreadPips { get; set; }

[Parameter("Min Slope (pips/bar)", DefaultValue = 2.0, MinValue = 0, Group = "Entry Filters")]
public double MinSlopePipsPerBar { get; set; }

[Parameter("Slope Strength Lookback (bars)", DefaultValue = 3, MinValue = 1, Group = "Entry Filters")]
public int SlopeStrengthLookback { get; set; }

[Parameter("Require Reclaim Confirmation", DefaultValue = false, Group = "Entry Filters")]
public bool RequireReclaimConfirmation { get; set; }

[Parameter("Reclaim Close Buffer (pips)", DefaultValue = 0.0, MinValue = 0, Group = "Entry Filters")]
public double ReclaimCloseBufferPips { get; set; }

[Parameter("Reclaim Mode", DefaultValue = ReclaimModeEnum.NextBar, Group = "Entry Filters")]
public ReclaimModeEnum ReclaimMode { get; set; }

[Parameter("Reclaim Lookback (bars)", DefaultValue = 3, MinValue = 1, Group = "Entry Filters")]
public int ReclaimLookbackBars { get; set; }

[Parameter("Require Reclaim Candle Direction", DefaultValue = false, Group = "Entry Filters")]
public bool RequireReclaimCandleDirection { get; set; }

[Parameter("Enable Macro Trend Filter", DefaultValue = false, Group = "Entry Filters")]
public bool EnableMacroTrendFilter { get; set; }

[Parameter("Macro Slope Lookback (bars)", DefaultValue = 24, MinValue = 2, Group = "Entry Filters")]
public int MacroSlopeLookbackBars { get; set; }

[Parameter("Macro Min Slope / ATR per bar", DefaultValue = 0.04, MinValue = 0, Group = "Entry Filters")]
public double MacroMinSlopeAtrRatioPerBar { get; set; }

[Parameter("Allow Counter-Trend Trades", DefaultValue = false, Group = "Entry Filters")]
public bool AllowCounterTrendTrades { get; set; }

[Parameter("Counter-Trend Min ADX", DefaultValue = 30.0, MinValue = 0, Group = "Entry Filters")]
public double CounterTrendMinAdx { get; set; }


[Parameter("Cooldown Bars", DefaultValue = 1, MinValue = 0, Group = "Entry Filters")]
public int CooldownBars { get; set; }



[Parameter("Min Env Width / ATR", DefaultValue = 0.20, MinValue = 0, Group = "Entry Filters")]  // v22 UPDATE: 0.4→0.20 (analysis shows 0.4 still too high)
public double MinEnvWidthAtrRatio { get; set; }

[Parameter("Max Env Width / ATR", DefaultValue = 3.0, MinValue = 0, Group = "Entry Filters")]
public double MaxEnvWidthAtrRatio { get; set; }

[Parameter("Min Slope / ATR per bar", DefaultValue = 0.06, MinValue = 0, Group = "Entry Filters")]
public double MinSlopeAtrRatioPerBar { get; set; }

[Parameter("Enable ADX Filter", DefaultValue = true, Group = "Entry Filters")]
public bool EnableAdxFilter { get; set; }

[Parameter("ADX Period", DefaultValue = 14, MinValue = 3, Group = "Entry Filters")]
public int AdxPeriod { get; set; }

[Parameter("Min ADX", DefaultValue = 12.0, MinValue = 0, Group = "Entry Filters")]  // FIX: Lowered from 18.0 to 12.0
public double MinAdx { get; set; }

[Parameter("Max ATR Spike Ratio", DefaultValue = 2.5, MinValue = 1.0, Group = "Entry Filters")]  // FIX: Increased from 2.0 to 2.5
public double MaxAtrSpikeRatio { get; set; }

[Parameter("ATR Spike Lookback (bars)", DefaultValue = 50, MinValue = 10, Group = "Entry Filters")]
public int AtrSpikeLookback { get; set; }

[Parameter("Cooldown After Stop Loss (bars)", DefaultValue = 2, MinValue = 0, Group = "Entry Filters")]
public int CooldownAfterStopLossBars { get; set; }





        // === Adaptive Regime Engine ===
        [Parameter("Enable Adaptive Engine", DefaultValue = true, Group = "Adaptive Engine")]
        public bool EnableAdaptiveEngine { get; set; }

        [Parameter("Regime Confirm Bars", DefaultValue = 3, MinValue = 1, Group = "Adaptive Engine")]
        public int RegimeConfirmBars { get; set; }

        [Parameter("Trend ADX Min", DefaultValue = 25.0, MinValue = 0, Group = "Adaptive Engine")]
        public double RegimeTrendAdxMin { get; set; }

        [Parameter("Range ADX Max", DefaultValue = 18.0, MinValue = 0, Group = "Adaptive Engine")]
        public double RegimeRangeAdxMax { get; set; }

        [Parameter("Trend Min Slope / ATR per bar", DefaultValue = 0.06, MinValue = 0, Group = "Adaptive Engine")]
        public double RegimeTrendMinSlopeAtrRatioPerBar { get; set; }

        [Parameter("Range Max Slope / ATR per bar", DefaultValue = 0.03, MinValue = 0, Group = "Adaptive Engine")]
        public double RegimeRangeMaxSlopeAtrRatioPerBar { get; set; }

        [Parameter("Block High Volatility", DefaultValue = true, Group = "Adaptive Engine")]
        public bool BlockHighVolatilityRegime { get; set; }

        [Parameter("Use Adaptive Exit Engine", DefaultValue = true, Group = "Adaptive Engine")]
        public bool UseAdaptiveExitEngine { get; set; }

        [Parameter("Trend: Pullback Zone %", DefaultValue = 0.0, MinValue = 0, MaxValue = 1, Group = "Adaptive Engine")]
        public double TrendPullbackZonePct { get; set; }

        [Parameter("Range: Exit at Midline", DefaultValue = true, Group = "Adaptive Engine")]
        public bool RangeExitAtMidline { get; set; }

        [Parameter("Range: Max Hold Bars", DefaultValue = 24, MinValue = 1, Group = "Adaptive Engine")]
        public int RangeMaxHoldBars { get; set; }

        [Parameter("Trend: Chandelier Trail", DefaultValue = true, Group = "Adaptive Engine")]
        public bool TrendUseChandelierTrail { get; set; }

        [Parameter("Trail Lookback Bars", DefaultValue = 22, MinValue = 2, Group = "Adaptive Engine")]
        public int TrailLookbackBars { get; set; }

        [Parameter("Trail ATR Mult", DefaultValue = 3.0, MinValue = 0.1, Group = "Adaptive Engine")]
        public double TrailAtrMult { get; set; }

        [Parameter("Trend: Move SL to BE after R", DefaultValue = 1.0, MinValue = 0, Group = "Adaptive Engine")]
        public double TrendMoveToBEAfterR { get; set; }

        [Parameter("Trend: Partial at 1R (%)", DefaultValue = 33.0, MinValue = 0, MaxValue = 100, Group = "Adaptive Engine")]
        public double TrendPartialAt1RPct { get; set; }


[Parameter("Max Consecutive Stop Losses", DefaultValue = 2, MinValue = 0, Group = "Entry Filters")]
public int MaxConsecutiveStopLosses { get; set; }

[Parameter("Stop Loss Pause (bars)", DefaultValue = 6, MinValue = 0, Group = "Entry Filters")]
public int StopLossPauseBars { get; set; }

[Parameter("Enable Early Invalidation Exit", DefaultValue = true, Group = "Order Management")]
public bool EnableEarlyInvalidationExit { get; set; }

[Parameter("Early Invalidation Bars", DefaultValue = 2, MinValue = 1, Group = "Order Management")]
public int EarlyInvalidationBars { get; set; }

[Parameter("Invalidation Band Buffer (pips)", DefaultValue = 5.0, MinValue = 0, Group = "Order Management")]
public double InvalidationBandBufferPips { get; set; }

[Parameter("Min Stop = Envelope HalfWidth x", DefaultValue = 1.0, MinValue = 0, Group = "Order Management")]
public double MinStopEnvelopeFactor { get; set; }

[Parameter("Max Stop (pips, 0=off)", DefaultValue = 200.0, MinValue = 0, Group = "Order Management")]
public double MaxStopPips { get; set; }

// === Risk Management ===
[Parameter("Use Risk-Based Sizing", DefaultValue = false, Group = "Risk Management")]
public bool UseRiskBasedSizing { get; set; }

[Parameter("Risk % of Equity", DefaultValue = 0.5, MinValue = 0.01, Group = "Risk Management")]
public double RiskPercentOfEquity { get; set; }

[Parameter("Min Lots", DefaultValue = 0.01, MinValue = 0.01, Group = "Risk Management")]
public double MinLots { get; set; }

[Parameter("Max Lots", DefaultValue = 5.0, MinValue = 0.01, Group = "Risk Management")]
public double MaxLots { get; set; }

[Parameter("Use Regime-Based Sizing", DefaultValue = true, Group = "Risk Management")]
public bool UseRegimeBasedSizing { get; set; }

[Parameter("Risk Mult: Trend", DefaultValue = 1.0, MinValue = 0, Group = "Risk Management")]
public double RiskMultiplierTrend { get; set; }

[Parameter("Risk Mult: Range", DefaultValue = 0.5, MinValue = 0, Group = "Risk Management")]
public double RiskMultiplierRange { get; set; }

[Parameter("Risk Mult: Transition", DefaultValue = 0.25, MinValue = 0, Group = "Risk Management")]
public double RiskMultiplierTransition { get; set; }

[Parameter("Enable Range Trades", DefaultValue = false, Group = "Adaptive Engine")]
public bool EnableRangeTrades { get; set; }

// === v25: Trend Quality Filters ===
[Parameter("Trend Score Min", DefaultValue = 0.50, MinValue = 0, MaxValue = 1, Group = "v25 Filters")]
public double TrendScoreMin { get; set; }

[Parameter("DI Delta Min", DefaultValue = 8.0, MinValue = 0, Group = "v25 Filters")]
public double DiDeltaMin { get; set; }

[Parameter("ADX Rising Bars", DefaultValue = 3, MinValue = 0, Group = "v25 Filters")]
public int AdxRisingBars { get; set; }

[Parameter("ER Period (Efficiency Ratio)", DefaultValue = 20, MinValue = 5, Group = "v25 Filters")]
public int ErPeriod { get; set; }

// === v25: Chop Lock ===
[Parameter("Enable Chop Lock", DefaultValue = true, Group = "v25 Filters")]
public bool EnableChopLock { get; set; }

[Parameter("Chop Window Bars", DefaultValue = 30, MinValue = 10, Group = "v25 Filters")]
public int ChopWindowBars { get; set; }

[Parameter("Max Regime Changes", DefaultValue = 6, MinValue = 1, Group = "v25 Filters")]
public int MaxRegimeChanges { get; set; }

[Parameter("Chop Cooldown Bars", DefaultValue = 12, MinValue = 0, Group = "v25 Filters")]
public int ChopCooldownBars { get; set; }

// === v25: Regime-Based Exits ===
[Parameter("Trend BE After R", DefaultValue = 1.0, MinValue = 0, Group = "v25 Exits")]
public double V25TrendBeAfterR { get; set; }

[Parameter("Range BE After R", DefaultValue = 0.45, MinValue = 0, Group = "v25 Exits")]
public double V25RangeBeAfterR { get; set; }

[Parameter("Chop/Transition BE After R", DefaultValue = 0.35, MinValue = 0, Group = "v25 Exits")]
public double V25ChopBeAfterR { get; set; }

[Parameter("Trend Time Stop Bars (0=off)", DefaultValue = 0, MinValue = 0, Group = "v25 Exits")]
public int TrendTimeStopBars { get; set; }

[Parameter("Range Time Stop Bars", DefaultValue = 24, MinValue = 1, Group = "v25 Exits")]
public int V25RangeTimeStopBars { get; set; }

[Parameter("Chop Time Stop Bars", DefaultValue = 8, MinValue = 1, Group = "v25 Exits")]
public int ChopTimeStopBars { get; set; }

[Parameter("Enable v25 Entry Gate", DefaultValue = true, Group = "v25 Filters")]
public bool EnableV25EntryGate { get; set; }

[Parameter("Enable v25 Regime Exits", DefaultValue = true, Group = "v25 Exits")]
public bool EnableV25RegimeExits { get; set; }

// ========== v26 ENTRY CONFIRMATION FILTERS ==========
[Parameter("Enable v26 Entry Confirmation", DefaultValue = true, Group = "v26 Entry Confirmation")]
public bool EnableV26EntryConfirmation { get; set; }

[Parameter("RSI Period", DefaultValue = 14, MinValue = 5, MaxValue = 50, Group = "v26 Entry Confirmation")]
public int RsiPeriod { get; set; }

[Parameter("RSI Overbought (block buys above)", DefaultValue = 70, MinValue = 50, MaxValue = 85, Group = "v26 Entry Confirmation")]
public int RsiOverbought { get; set; }

[Parameter("RSI Oversold (block sells below)", DefaultValue = 30, MinValue = 15, MaxValue = 50, Group = "v26 Entry Confirmation")]
public int RsiOversold { get; set; }

[Parameter("Require Candle Direction Match", DefaultValue = false, Group = "v26 Entry Confirmation")]
public bool RequireCandleDirection { get; set; }

[Parameter("Close Near Envelope Pct (0=off)", DefaultValue = 0, MinValue = 0, MaxValue = 50, Group = "v26 Entry Confirmation")]
public int CloseNearEnvelopePct { get; set; }

// ========== v29 VISION CONFIRMATION ENGINE (VCE) ==========
[Parameter("VCE Mode", DefaultValue = VCEModeEnum.LogOnly, Group = "v29 VCE")]
public VCEModeEnum VCEMode { get; set; }

[Parameter("VCE Min Confidence to Block", DefaultValue = 0.7, MinValue = 0.5, MaxValue = 1.0, Group = "v29 VCE")]
public double VCEMinConfidenceToBlock { get; set; }

[Parameter("VCE Log Folder", DefaultValue = @"D:\HNE-bot-log\vce", Group = "v29 VCE")]
public string VCELogFolder { get; set; }

[Parameter("VCE Screenshot Timeframes", DefaultValue = "H4,D1", Group = "v29 VCE")]
public string VCEScreenshotTimeframes { get; set; }

[Parameter("VCE Use Vision API", DefaultValue = false, Group = "v29 VCE Vision")]
public bool VCEUseVisionAPI { get; set; }

[Parameter("OpenAI API Key", DefaultValue = "", Group = "v29 VCE Vision")]
public string OpenAiApiKey { get; set; }

[Parameter("OpenAiModel", DefaultValue = "gpt-5.2", Group = "v29 VCE Vision")]
public string OpenAiModel { get; set; }

[Parameter("Vision API Timeout Sec", DefaultValue = 30, MinValue = 5, MaxValue = 120, Group = "v29 VCE Vision")]
public int VisionApiTimeoutSec { get; set; }

// ========== v30 REGIME GATE CALIBRATION ==========
[Parameter("Regime Gate Mode", DefaultValue = RegimeGateModeEnum.LogOnly, Group = "v30 Regime Gate")]
public RegimeGateModeEnum RegimeGateMode { get; set; }

[Parameter("Enable v30 Combined Log", DefaultValue = true, Group = "v30 Logging")]
public bool EnableV30CombinedLog { get; set; }

// ========== v30 RELAXED FILTERS (for calibration testing) ==========
// Note: These override v25 defaults to allow more trades through for measurement
[Parameter("v30 TrendScore Min", DefaultValue = 0.50, MinValue = 0, MaxValue = 1, Group = "v30 Relaxed Filters")]
public double V30TrendScoreMin { get; set; }

[Parameter("v30 Min ADX", DefaultValue = 10.0, MinValue = 0, Group = "v30 Relaxed Filters")]
public double V30MinAdx { get; set; }

[Parameter("v30 Min Env Width ATR Ratio", DefaultValue = 0.15, MinValue = 0, Group = "v30 Relaxed Filters")]
public double V30MinEnvWidthAtrRatio { get; set; }

[Parameter("v30 DI Delta Min", DefaultValue = 5.0, MinValue = 0, Group = "v30 Relaxed Filters")]
public double V30DiDeltaMin { get; set; }

[Parameter("Use v30 Relaxed Filters", DefaultValue = true, Group = "v30 Relaxed Filters")]
public bool UseV30RelaxedFilters { get; set; }

// ========== v29 IMPROVED POSITION SIZING ==========
[Parameter("Base Lot Size", DefaultValue = 0.10, MinValue = 0.01, Group = "v29 Sizing")]
public double V29BaseLotSize { get; set; }

[Parameter("Trend Size Multiplier", DefaultValue = 1.5, MinValue = 0.5, MaxValue = 3.0, Group = "v29 Sizing")]
public double V29TrendSizeMultiplier { get; set; }

[Parameter("Range Size Multiplier", DefaultValue = 0.75, MinValue = 0.1, MaxValue = 1.5, Group = "v29 Sizing")]
public double V29RangeSizeMultiplier { get; set; }

[Parameter("High Quality Signal Multiplier", DefaultValue = 1.25, MinValue = 1.0, MaxValue = 2.0, Group = "v29 Sizing")]
public double V29HighQualityMultiplier { get; set; }

[Parameter("High Quality TrendScore Min", DefaultValue = 0.75, MinValue = 0.6, MaxValue = 0.95, Group = "v29 Sizing")]
public double V29HighQualityTrendScoreMin { get; set; }

[Parameter("Max Equity Risk Pct", DefaultValue = 2.0, MinValue = 0.5, MaxValue = 5.0, Group = "v29 Sizing")]
public double V29MaxEquityRiskPct { get; set; }

// === Trace Logging ===
[Parameter("Enable Trace Logging", DefaultValue = true, Group = "Trace Logging")]
public bool EnableTraceLogging { get; set; }

[Parameter("Trace Level", DefaultValue = 1, MinValue = 0, MaxValue = 3, Group = "Trace Logging")]
public int TraceLevel { get; set; } // 0=Off, 1=TradeOnly, 2=Decisions, 3=Verbose

[Parameter("Trace Bars Around Entry", DefaultValue = 10, MinValue = 0, Group = "Trace Logging")]
public int TraceBarsAroundEntry { get; set; }

        #endregion

        #region Private Fields

        // Current timeframe data
        private double[] smoothedCore;
        private double[] upperArray;
        private double[] lowerArray;
        private double[] emaArray;
        
        // v29: VCE state
        private StreamWriter _vceLogWriter;
        private readonly object _vceLogLock = new object();
        private HttpClient _vceHttpClient;
        private bool _vceVisionApiAvailable = false;

        // v30: Combined log state (EVAL + CLOSE in single file)
        private StreamWriter _v30CombinedLogWriter;
        private readonly object _v30LogLock = new object();
        private long _nextEvalId = 1;
        private readonly Dictionary<long, long> _positionToEvalId = new Dictionary<long, long>();  // positionId -> evalId
        private readonly Dictionary<long, string> _positionToSignalTag = new Dictionary<long, string>();  // positionId -> signalTag
        private readonly Dictionary<long, bool> _evalIdRegimeWouldBlock = new Dictionary<long, bool>();  // evalId -> regimeWouldBlock

        // Multi-timeframe data
        private Bars htfBars;
        private double[] htfSmoothed;
        private TimeFrame htfTimeFrame;
        
        // Working timeframe (can be different from chart timeframe)
        private Bars workingBars;
        private TimeFrame workingTimeframe;

        // Indicators
        private ExponentialMovingAverage ema;
        private AverageTrueRange atr;
        private SimpleMovingAverage atrSma;
        private DirectionalMovementSystem adx;
        private RelativeStrengthIndex rsi;  // v26: RSI for entry confirmation

        // === v25: Chop Lock state ===
        private Queue<RegimeStateEnum> _regimeHistory = new Queue<RegimeStateEnum>();
        private int _chopCooldownLeft = 0;

        // === v25: Per-trade enhanced stats ===
        private class V25TradeStats
        {
            public double MfePips { get; set; }
            public double MaePips { get; set; }
            public int BarsHeld { get; set; }
            public double TrendScore { get; set; }
            public double DiPlus { get; set; }
            public double DiMinus { get; set; }
            public double AdxAtEntry { get; set; }
            public RegimeStateEnum RegimeAtEntry { get; set; }
        }
        private readonly Dictionary<long, V25TradeStats> _v25Stats = new Dictionary<long, V25TradeStats>();

// Position tracking
        private Dictionary<long, TradeType> positionTypes = new Dictionary<long, TradeType>();
        
        // === Adaptive regime state ===
        private RegimeStateEnum currentRegime = RegimeStateEnum.Transition;
        private RegimeStateEnum pendingRegime = RegimeStateEnum.Transition;
        private int pendingRegimeBars = 0;

        private readonly Dictionary<long, RegimeStateEnum> positionEntryRegime = new Dictionary<long, RegimeStateEnum>();
        private readonly Dictionary<long, bool> partial1RDone = new Dictionary<long, bool>();
        private Dictionary<long, int> fibLevelsHit = new Dictionary<long, int>();
        private Dictionary<long, List<double>> fibPrices = new Dictionary<long, List<double>>();
        private Dictionary<long, double> originalSL = new Dictionary<long, double>();
        private Dictionary<long, double> entryPrices = new Dictionary<long, double>();

        // Signal tracking
        private int lastCalculatedIndex = -1;
        private int lastTradeBarIndex = -1;
        // Cross+Retest state
        private int lastBuyCrossBar = -1;
        private int lastSellCrossBar = -1;
        private bool buyRetestSeen = false;
        private bool sellRetestSeen = false;
        private int buyRetestSeenBar = -1;
        private int sellRetestSeenBar = -1;
 // Prevent multiple trades on same bar
        private List<SignalInfo> historicalSignals = new List<SignalInfo>();

        // Logging state
        private readonly Dictionary<long, string> tradeLogFolders = new Dictionary<long, string>();
        private readonly Dictionary<long, DateTime> tradeOpenTimes = new Dictionary<long, DateTime>();
        private readonly Dictionary<long, double> lastScreenshotPrices = new Dictionary<long, double>();
        private readonly Dictionary<long, DateTime> lastSnapshotTimes = new Dictionary<long, DateTime>();
        private readonly Dictionary<long, int> eventCounters = new Dictionary<long, int>();
        private readonly Dictionary<long, int> snapshotCounters = new Dictionary<long, int>();
        

private readonly Dictionary<long, double> positionLots = new Dictionary<long, double>();



        private readonly Dictionary<long, int> positionOpenBarIndex = new Dictionary<long, int>();
        private readonly Dictionary<long, double> entryEnvWidthPips = new Dictionary<long, double>();
        private readonly Dictionary<long, double> entrySlopePipsPerBar = new Dictionary<long, double>();
        private readonly Dictionary<long, double> entryAtrPips = new Dictionary<long, double>();
        private readonly Dictionary<long, double> entryAdx = new Dictionary<long, double>();
        private readonly Dictionary<long, string> forcedCloseReasons = new Dictionary<long, string>();

        // Enhanced trade tracking (Priority 4: MAE/MFE, exit reasons)
        private readonly Dictionary<long, double> positionMAE = new Dictionary<long, double>(); // Max Adverse Excursion in pips
        private readonly Dictionary<long, double> positionMFE = new Dictionary<long, double>(); // Max Favorable Excursion in pips
        private readonly Dictionary<long, string> positionExitReason = new Dictionary<long, string>();
        private readonly Dictionary<long, string> positionSetupType = new Dictionary<long, string>(); // "TrendPullback" / "RangeReclaim"

        // Trace logging system
        private CsvTraceLogger traceLogger;
        private long _nextTraceId = 1;
        private readonly Dictionary<long, long> _traceToPosition = new Dictionary<long, long>();
        private readonly Dictionary<long, long> _positionToTrace = new Dictionary<long, long>();

        private int lastStopLossBarIndex = int.MinValue;
        private int pauseTradingUntilBarIndex = int.MinValue;
        private int consecutiveStopLosses = 0;
// Run-level logging
private string decisionLogCsvPath;
private StreamWriter decisionLogWriter;
private readonly object decisionLogLock = new object();
private DateTime runStartWallClockUtc = DateTime.UtcNow;

        // Tick data logging
        private string tickDataCsvPath;
        private readonly object tickLogLock = new object();
        
        // Signal tracking for regime analysis
        private List<SignalRecord> allSignals = new List<SignalRecord>();
        
        // EMA cross tracking for active monitoring (also used for Cross+Retest)
        private readonly Dictionary<int, string> emaCrosses = new Dictionary<int, string>();

        // Drawing colors
        private Color upColor = Color.LimeGreen;
        private Color downColor = Color.Red;
        private Color neutralColor = Color.Gray;
        private Color envelopeUpperColor = Color.Teal;
        private Color envelopeLowerColor = Color.Orange;
        private Color emaColor = Color.Blue;
        private Color fibColor = Color.Yellow;
        private Color slColor = Color.Red;
        private Color tpColor = Color.Lime;

        #endregion

        #region Helper Classes
        
        private class SignalRecord
        {
            public DateTime Time { get; set; }
            public string SignalType { get; set; } // BUY_CROSS, SELL_CROSS
            public RegimeStateEnum Regime { get; set; }
            public bool WasBlocked { get; set; }
            public string BlockReason { get; set; } // Regime block reason
            public string FilterBlockReason { get; set; } // Filter block reason (ENV/ATR, ADX, etc.)
            public bool WasExecuted { get; set; }
            public double EntryPrice { get; set; }
            public double? ExitPrice { get; set; }
            public double? ProfitPips { get; set; }
            public int BarIndex { get; set; }
            public double ATR { get; set; }
            public double ADX { get; set; }
            public double EnvelopeWidth { get; set; }
        }

        private class SignalInfo
        {
            public DateTime Time { get; set; }
            public TradeType Type { get; set; }
            public double EntryPrice { get; set; }
            public double StopLoss { get; set; }
            public List<double> FibLevels { get; set; }
            public int BarIndex { get; set; }
        }

        // v29: VCE Analysis Response
        private class VCEAnalysisResult
        {
            public VCEDecisionEnum Decision { get; set; }
            public string DetectedRegime { get; set; }  // TREND_UP, TREND_DOWN, RANGE, TRANSITION, VOLATILE_CHOP
            public double Confidence { get; set; }
            public List<string> BlockReasons { get; set; }
            public List<string> AllowReasons { get; set; }
            public Dictionary<string, bool> RiskFlags { get; set; }
            public string Notes { get; set; }
            public long AnalysisTimeMs { get; set; }
            public string ScreenshotPath { get; set; }
            
            public VCEAnalysisResult()
            {
                BlockReasons = new List<string>();
                AllowReasons = new List<string>();
                RiskFlags = new Dictionary<string, bool>();
            }
        }

        #endregion

        #region OnStart

        protected override void OnStart()
        {
            runStartWallClockUtc = DateTime.UtcNow;

// Initialize arrays
            smoothedCore = Array.Empty<double>();
            upperArray = Array.Empty<double>();
            lowerArray = Array.Empty<double>();
            emaArray = Array.Empty<double>();

            // Setup working timeframe
            SetupWorkingTimeframe();

            // Initialize indicators
            ema = Indicators.ExponentialMovingAverage(EmaSource, EmaPeriod);

            // ATR is used for dynamic SL, filters, and volatility regime checks
            atr = Indicators.AverageTrueRange(AtrPeriod, MovingAverageType.Simple);
            atrSma = Indicators.SimpleMovingAverage(atr.Result, AtrSpikeLookback);

            if (EnableAdxFilter)
                adx = Indicators.DirectionalMovementSystem(AdxPeriod);

            // v25: Always initialize ADX for TrendScore calculation (even if filter disabled)
            if (adx == null)
                adx = Indicators.DirectionalMovementSystem(AdxPeriod);

            // v26: Initialize RSI for entry confirmation
            if (EnableV26EntryConfirmation)
                rsi = Indicators.RelativeStrengthIndex(workingBars.ClosePrices, RsiPeriod);

            // Setup higher timeframe
            SetupHigherTimeframe();
            
            // Initialize HTF historical data if HTF filter is enabled
            if (EnableHTFFilter)
            {
                InitializeHTFHistoricalData();
            }

            // Calculate historical signals if enabled
            if (ShowHistoricalSignals)
            {
                CalculateHistoricalSignals();
            }
            
            // Subscribe to position events for logging
            Positions.Closed += OnPositionClosed;
            Positions.Opened += OnPositionOpenedV25;  // v25: Enhanced position tracking
            Positions.Closed += OnPositionClosedV25;  // v25: Enhanced close logging
            
            // Initialize tick data CSV
            InitializeTickDataCSV();


            // Run folder isolation + decision log
            EnsureRunLogFolder();
            InitializeDecisionLog();
            
            // Initialize trace logging
            if (EnableTraceLogging)
            {
                var traceFolder = Path.Combine(LogFolder, $"trace_{RunTag}_{runStartWallClockUtc:yyyyMMdd_HHmmss}");
                Directory.CreateDirectory(traceFolder);
                var tracePath = Path.Combine(traceFolder, "trace.csv");
                traceLogger = new CsvTraceLogger(tracePath, true);
                traceLogger.Open();
                Print($"Trace logging enabled: {tracePath}");
            }
            
            // v29: Initialize VCE logging
            InitializeVCELogging();
            
            // v30: Initialize combined EVAL+CLOSE log
            InitializeV30CombinedLog();
            
            Print("=== NadarayaWatsonEnvelopeRobot v30 STARTED ===");
            Print("=== v30: Regime Calibration + VCE Outcome Tracking ===");
            Print($"Live Trading: {(EnableLive ? "ENABLED" : "DISABLED")}");
            Print($"Chart Timeframe: {TimeFrame}");
            Print($"Working Timeframe: {workingTimeframe}");
            Print($"HTF Filter: {(EnableHTFFilter ? "ENABLED" : "DISABLED")}");
            Print($"Higher Timeframe: {htfTimeFrame} (Mode: {HTFMode})");
            Print($"EMA Period: {EmaPeriod}, Bandwidth: {Bandwidth}, Multiplier: {Multiplier}");
            Print($"Exit Mode: {ExitMode}");
            Print($"Sub-Orders: {SubOrders}");
            Print($"Show Historical Signals: {ShowHistoricalSignals}");
            Print($"Max Trades: {MaxTrades}, Order Amount: {OrderAmount} lots");
            
            // v30 settings
            Print($"[v30] Regime Gate Mode: {RegimeGateMode}");
            Print($"[v30] Combined Log: {(EnableV30CombinedLog ? "ON" : "OFF")}");
            Print($"[v30] Relaxed Filters: {(UseV30RelaxedFilters ? "ON" : "OFF")}");
            if (UseV30RelaxedFilters)
                Print($"[v30] TrendScoreMin: {V30TrendScoreMin:F2}, MinAdx: {V30MinAdx:F1}, MinEnvAtr: {V30MinEnvWidthAtrRatio:F2}");
            
            // v25 settings
            Print($"[v25] Entry Gate: {(EnableV25EntryGate ? "ON" : "OFF")}, TrendScoreMin: {TrendScoreMin:F2}");
            Print($"[v25] Chop Lock: {(EnableChopLock ? "ON" : "OFF")}, Window: {ChopWindowBars}, MaxChanges: {MaxRegimeChanges}");
            Print($"[v25] Regime Exits: {(EnableV25RegimeExits ? "ON" : "OFF")}, TrendBE: {V25TrendBeAfterR:F2}R, RangeBE: {V25RangeBeAfterR:F2}R");
            
            // v26 settings
            Print($"[v26] Entry Confirmation: {(EnableV26EntryConfirmation ? "ON" : "OFF")}");
            if (EnableV26EntryConfirmation)
            {
                Print($"[v26] RSI Period: {RsiPeriod}, Overbought: {RsiOverbought}, Oversold: {RsiOversold}");
                Print($"[v26] Candle Direction: {(RequireCandleDirection ? "ON" : "OFF")}, Close Near Envelope: {CloseNearEnvelopePct}%");
            }
            
            // v29 settings
            Print($"[v29] VCE Mode: {VCEMode}, Min Confidence to Block: {VCEMinConfidenceToBlock:F2}");
            Print($"[v29] Base Lot Size: {V29BaseLotSize:F2}, Trend Mult: {V29TrendSizeMultiplier:F2}x, Range Mult: {V29RangeSizeMultiplier:F2}x");
            Print($"[v29] High Quality Mult: {V29HighQualityMultiplier:F2}x (when TrendScore >= {V29HighQualityTrendScoreMin:F2})");
            Print($"[v29] Max Equity Risk: {V29MaxEquityRiskPct:F2}%");
        }

        #endregion

        #region OnTick

        protected override void OnTick()
        {
            int index = workingBars.Count - 2;
            if (index < 2) return;
            
            // Get current values
            double currentBid = Symbol.Bid;
            double currentAsk = Symbol.Ask;
            double smoothed = index < smoothedCore.Length ? smoothedCore[index] : double.NaN;
            double upperVal = index < upperArray.Length ? upperArray[index] : double.NaN;
            double lowerVal = index < lowerArray.Length ? lowerArray[index] : double.NaN;
            double currentEma = index < emaArray.Length ? emaArray[index] : double.NaN;
            
            if (double.IsNaN(smoothed) || double.IsNaN(upperVal) || double.IsNaN(lowerVal) || double.IsNaN(currentEma))
                return;
            
            // Determine signal status
            string signalStatus = "NO";
            
            bool trendUp = IsSlopeUp(index);
            bool trendDown = IsSlopeDown(index);
            
            // Get HTF trend confirmation
            bool htfTrendUp = true, htfTrendDown = true;
            if (EnableHTFFilter && htfBars != null)
            {
                int htfIndex = htfBars.Count - 1;
                if (htfIndex >= 2 && htfIndex < htfSmoothed.Length)
                {
                    htfTrendUp = IsSlopeUpMTF(htfIndex, htfSmoothed);
                    htfTrendDown = IsSlopeDownMTF(htfIndex, htfSmoothed);
                }
            }
            
            bool trendConfirmedBuy = EnableHTFFilter ? (trendUp && htfTrendUp) : trendUp;
            bool trendConfirmedSell = EnableHTFFilter ? (trendDown && htfTrendDown) : trendDown;
            
            // Determine LTF smooth color
            string ltfSmoothColor = "GRAY";
            if (trendConfirmedBuy)
                ltfSmoothColor = "GREEN";
            else if (trendConfirmedSell)
                ltfSmoothColor = "RED";
            
            // Determine HTF smooth color
            string htfSmoothColor = "GRAY";
            if (htfTrendUp)
                htfSmoothColor = "GREEN";
            else if (htfTrendDown)
                htfSmoothColor = "RED";
            
            // Determine price situation relative to envelope
            string situation = "IN";
            if (currentBid >= upperVal)
                situation = "HIGH";
            else if (currentBid <= lowerVal)
                situation = "LOW";
            
            // Check for active cross monitoring (within 10 bars)
            bool inBuyMonitoring = (lastBuyCrossBar >= 0 && index - lastBuyCrossBar <= 10);
            bool inSellMonitoring = (lastSellCrossBar >= 0 && index - lastSellCrossBar <= 10);
            
            if (inBuyMonitoring)
            {
                if (currentBid <= lowerVal)
                    signalStatus = "BUY";
            }
            
            if (inSellMonitoring)
            {
                if (currentAsk >= upperVal)
                    signalStatus = "SELL";
            }
            
            // Log tick data to CSV
            LogTickData(Server.Time, signalStatus, htfSmoothColor, ltfSmoothColor, situation, upperVal, lowerVal, currentBid, currentEma);
            
            // Active envelope monitoring during cross window
            if (EnableLive && Positions.Count < MaxTrades)
            {
                CheckActiveEnvelopeTouch(index, smoothed, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell);
            }
        }

        #endregion

        #region OnBar

        protected override void OnBar()
        {
            // Check if live trading is enabled
            if (!EnableLive)
            {
                Print("[DISABLED] Live trading is disabled. Enable 'EnableLive' parameter to trade.");
                return;
            }

            int index = workingBars.Count - 1;
            if (index < 0)
                return;

            // Expand arrays if needed
            ResizeArraysIfNeeded(index);

            int neededBars = Math.Max(Math.Max(Bandwidth, SlopeConfirmBars), EmaPeriod);
            if (index < neededBars)
            {
                Print($"OnBar(index={index}): Not enough bars yet (need {neededBars}).");
                return;
            }

            // 1) Calculate Nadaraya Watson smoothed line
            double smoothed = ComputeNadarayaWatson(index, workingBars);
            smoothedCore[index] = smoothed;

            // 2) Calculate envelope
            double mae = ComputeMeanAbsError(index, smoothed, workingBars);
            double upperVal = smoothed + mae * Multiplier;
            double lowerVal = smoothed - mae * Multiplier;

            upperArray[index] = upperVal;
            lowerArray[index] = lowerVal;

            // 3) Calculate EMA
            double currentEma = ema.Result[index];
            emaArray[index] = currentEma;

            // 4) Update multi-timeframe data
            UpdateMultiTimeframeData();

            // 5) Check trend direction from smoothed line
            bool currentTrendUp = IsSlopeUp(index);
            bool currentTrendDown = IsSlopeDown(index);

            // 6) Draw indicators on chart
            if (ShowIndicators)
            {
                DrawIndicators(index, smoothed, upperVal, lowerVal, currentTrendUp, currentTrendDown);
            }

            // REMOVED: lastCalculatedIndex guard - it was preventing signal detection from running
            // We need intrabar detection, so OnBar must execute fully on every call

            // 7) Higher timeframe trend confirmation
            bool htfTrendUp = true, htfTrendDown = true;

            if (EnableHTFFilter && htfBars != null)
            {
                int htfIndex = htfBars.Count - 1;
                if (htfIndex >= 2)
                {
                    // Calculate current HTF bar
                    double htfSmoothValue = ComputeNadarayaWatson(htfIndex, htfBars);
                    if (htfSmoothed.Length <= htfIndex)
                        Array.Resize(ref htfSmoothed, htfIndex + 1);
                    
                    htfSmoothed[htfIndex] = htfSmoothValue;
                    
                    // Ensure previous bar is also calculated (safety check)
                    if (htfIndex > 0 && (htfSmoothed[htfIndex - 1] == 0 || double.IsNaN(htfSmoothed[htfIndex - 1])))
                    {
                        htfSmoothed[htfIndex - 1] = ComputeNadarayaWatson(htfIndex - 1, htfBars);
                        Print($"  [HTF SAFETY] Calculated missing HTF bar {htfIndex - 1}");
                    }
                    
                    htfTrendUp = IsSlopeUpMTF(htfIndex, htfSmoothed);
                    htfTrendDown = IsSlopeDownMTF(htfIndex, htfSmoothed);
                }
            }

            // Combined trend filter (HTF optional)
            bool trendConfirmedBuy = EnableHTFFilter ? (currentTrendUp && htfTrendUp) : currentTrendUp;
            bool trendConfirmedSell = EnableHTFFilter ? (currentTrendDown && htfTrendDown) : currentTrendDown;

            // Log bar summary (condensed)
            Print($"📊 Bar {index} | Bid: {Symbol.Bid:F5} | Smooth: {smoothed:F5} | Upper: {upperVal:F5} | Lower: {lowerVal:F5}");
            if (EnableHTFFilter)
                Print($"   Trends - LTF: {(currentTrendUp ? "↑" : currentTrendDown ? "↓" : "→")} | HTF: {(htfTrendUp ? "↑" : htfTrendDown ? "↓" : "→")} | Confirmed: {(trendConfirmedBuy ? "BUY" : trendConfirmedSell ? "SELL" : "NONE")}");

            // 8) SIMPLIFIED DIRECT DETECTION (No monitoring windows, no complex method calls)
            // Check if bar touched envelope AND EMA crossed smoothed in last 10 bars
            // This approach eliminates silent crash issues from DetectAndTrackEMACross
            
            Print($"[DEBUG-OnBar] Bar {index} - About to check signals (Mode={StrategyMode}, Positions={Positions.Count})");
            
            if (Positions.Count >= MaxTrades)
            {
                Print($"  [SKIP] Positions.Count={Positions.Count} >= MaxTrades={MaxTrades}");
            }
            else
            {
                // CrossRetest mode uses its own detection
                if (StrategyMode == StrategyModeEnum.CrossRetest)
                {
                    Print($"[DEBUG-OnBar] Using CrossRetest detection");
                    DetectCrossRetestWindows(index);
                    CheckForEntryCrossRetest(index, smoothed, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell);
                }
                else if (StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine)
                {
                    // v24 fix: actually route AdaptiveRegime mode into the adaptive entry engine
                    Print($"[DEBUG-OnBar] Using AdaptiveRegime detection");
                    CheckForEntryAdaptive(index, smoothed, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell);
                }
                else
                {
                    // LegacyTouchEntry: direct detection
                    Print($"[DEBUG-OnBar] Calling CheckDirectEnvelopeTouchWithRecentCross");
                    CheckDirectEnvelopeTouchWithRecentCross(index, smoothed, currentEma, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell);
                    Print($"[DEBUG-OnBar] Returned from CheckDirectEnvelopeTouchWithRecentCross");
                }
            }


// Decision logging (one row per bar, configurable interval)
try
{
    // Recompute recent EMA cross flags for logging clarity
    bool recentBuyCrossLog = false;
    bool recentSellCrossLog = false;
    for (int i = 0; i < EmaCrossLookback; i++)
    {
        int checkIndex = index - i;
        if (checkIndex < 1) break;

        if (emaCrosses.ContainsKey(checkIndex))
        {
            if (emaCrosses[checkIndex] == "BUY") recentBuyCrossLog = true;
            if (emaCrosses[checkIndex] == "SELL") recentSellCrossLog = true;
        }
    }

    string signal = "NONE";
    string block = "";

    bool reclaimBuyLog = IsReclaimBuy(index, lowerVal);
    bool reclaimSellLog = IsReclaimSell(index, upperVal);

    bool buyTouchLog = workingBars.LowPrices[index] <= lowerVal;
    bool sellTouchLog = workingBars.HighPrices[index] >= upperVal;

    // Calculate slope variables for logging
    bool slopeUp = IsSlopeUp(index);
    bool slopeDown = IsSlopeDown(index);
    bool htfSlopeUp = true;
    bool htfSlopeDown = true;
    if (EnableMacroTrendFilter && htfBars != null)
    {
        int htfIndex = htfBars.Count - 1;
        if (htfIndex >= 0)
        {
            htfSlopeUp = IsSlopeUpMTF(htfIndex, htfSmoothed);
            htfSlopeDown = IsSlopeDownMTF(htfIndex, htfSmoothed);
        }
    }

    bool buyTrig = trendConfirmedBuy && recentBuyCrossLog && (RequireReclaimConfirmation ? reclaimBuyLog : buyTouchLog);
    bool sellTrig = trendConfirmedSell && recentSellCrossLog && (RequireReclaimConfirmation ? reclaimSellLog : sellTouchLog);

    if (buyTrig) signal = "BUY";
    else if (sellTrig) signal = "SELL";

    if (Positions.Count >= MaxTrades) { block = "MAXTRADES"; signal = "NONE"; }

    if (signal != "NONE")
    {
        string filterReason;
        double envWidthPips, slopePips, spreadPips;
        if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out filterReason, out envWidthPips, out slopePips, out spreadPips))
        {
            MarkSignalFilterBlocked(filterReason);
            block = filterReason;
            signal = "NONE";
        }
    }

    LogDecisionRow(index, Server.Time, Symbol.Bid, Symbol.Ask,
                   smoothed, upperVal, lowerVal,
                   slopeUp, slopeDown,
                   htfSlopeUp, htfSlopeDown,
                   trendConfirmedBuy, trendConfirmedSell,
                   recentBuyCrossLog, recentSellCrossLog,
                   signal, block);
}
catch { }

            // 10) Check for exit conditions on open positions
            CheckForExit(index, smoothed, upperVal, lowerVal);

            // 11) Trade management / exits
            if (StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine && UseAdaptiveExitEngine)
                ManageAdaptivePositions(index, smoothed, upperVal, lowerVal);
            else
                CheckFibonacciLevels();
        }

        #endregion

        #region EMA Cross Tracking

        private void DetectAndTrackEMACross(int index, double smoothed, double currentEma, bool trendConfirmedBuy, bool trendConfirmedSell)
        {
            if (index < 2) return;
            
            // Reset monitoring if cross is older than 10 bars
            if (lastBuyCrossBar >= 0 && index - lastBuyCrossBar > 10)
            {
                lastBuyCrossBar = -1;
                // removed ticksSinceBuyCross
            }
            
            if (lastSellCrossBar >= 0 && index - lastSellCrossBar > 10)
            {
                lastSellCrossBar = -1;
                // removed ticksSinceSellCross
            }
            
            // Look back up to 20 bars for EMA crosses
            int lookbackBars = Math.Min(20, index - 1);
            
            // Check for buy cross in last 20 bars (if not already monitoring)
            if (trendConfirmedBuy && lastBuyCrossBar < 0)
            {
                for (int i = 0; i <= lookbackBars; i++)
                {
                    int checkIndex = index - i;
                    if (checkIndex < 1) break;
                    
                    double emaOld = emaArray[checkIndex - 1];
                    double emaNew = emaArray[checkIndex];
                    double smoothOld = smoothedCore[checkIndex - 1];
                    double smoothNew = smoothedCore[checkIndex];
                    
                    bool crossedAbove = emaOld <= smoothOld && emaNew > smoothNew;
                    
                    if (crossedAbove)
                    {
                        lastBuyCrossBar = checkIndex;
                        // removed ticksSinceBuyCross
                        int barsAgo = index - checkIndex;
                        Print($"  🔔 BUY CROSS FOUND at bar {checkIndex} ({barsAgo} bars ago) - Active monitoring window: 10 bars");
                        break;
                    }
                }
            }
            
            // Check for sell cross in last 20 bars (if not already monitoring)
            if (trendConfirmedSell && lastSellCrossBar < 0)
            {
                for (int i = 0; i <= lookbackBars; i++)
                {
                    int checkIndex = index - i;
                    if (checkIndex < 1) break;
                    
                    double emaOld = emaArray[checkIndex - 1];
                    double emaNew = emaArray[checkIndex];
                    double smoothOld = smoothedCore[checkIndex - 1];
                    double smoothNew = smoothedCore[checkIndex];
                    
                    bool crossedBelow = emaOld >= smoothOld && emaNew < smoothNew;
                    
                    if (crossedBelow)
                    {
                        lastSellCrossBar = checkIndex;
                        // removed ticksSinceSellCross
                        int barsAgo = index - checkIndex;
                        Print($"  🔔 SELL CROSS FOUND at bar {checkIndex} ({barsAgo} bars ago) - Active monitoring window: 10 bars");
                        break;
                    }
                }
            }
        }

        /// <summary>
        /// SIMPLIFIED DIRECT DETECTION - Check if bar touched envelope AND EMA crossed in last 10 bars
        /// This eliminates complex state tracking and avoids cTrader backtest silent crash issues
        /// </summary>
        private void CheckDirectEnvelopeTouchWithRecentCross(int index, double smoothed, double currentEma, double upperVal, double lowerVal, bool trendConfirmedBuy, bool trendConfirmedSell)
        {
            if (index < 20) return;
            
            // Prevent same-bar trading
            if (lastTradeBarIndex == index) return;
            
            // Get bar OHLC for intrabar touch detection
            double barLow = workingBars.LowPrices[index];
            double barHigh = workingBars.HighPrices[index];
            double barClose = workingBars.ClosePrices[index];
            
            // BUY SIGNAL: Bar touched lower envelope AND EMA crossed above smoothed in last 10 bars
            if (trendConfirmedBuy && barLow <= lowerVal)
            {
                Print($"[DIRECT] Bar {index} touched lower envelope (barLow={barLow:F5}, lower={lowerVal:F5})");
                
                // Look back up to 10 bars for recent EMA cross
                bool foundRecentCross = false;
                int crossBar = -1;
                
                for (int lookback = 1; lookback <= 10 && index - lookback >= 1; lookback++)
                {
                    int checkIndex = index - lookback;
                    
                    // Safety: validate array bounds
                    if (checkIndex >= emaArray.Length || checkIndex - 1 < 0 || checkIndex >= smoothedCore.Length)
                        break;
                    
                    double emaOld = emaArray[checkIndex - 1];
                    double emaNew = emaArray[checkIndex];
                    double smoothOld = smoothedCore[checkIndex - 1];
                    double smoothNew = smoothedCore[checkIndex];
                    
                    bool crossedAbove = emaOld <= smoothOld && emaNew > smoothNew;
                    
                    if (crossedAbove)
                    {
                        foundRecentCross = true;
                        crossBar = checkIndex;
                        Print($"[DIRECT] Found EMA cross above at bar {checkIndex} ({lookback} bars ago)");
                        break;
                    }
                }
                
                if (foundRecentCross)
                {
                    Print($"✅ BUY SIGNAL: Touch at {index} + Cross at {crossBar}");
                    
                    // Check entry filters
                    if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out string filterReason, out double envWidthPips, out double slopePips, out double spreadPips))
                    {
                        Print($"❌ BUY BLOCKED: {filterReason}");
                        MarkSignalFilterBlocked(filterReason);
                        return;
                    }
                    
                    Print($"✅ All filters passed - executing BUY trade");
                    ExecuteTrade(TradeType.Buy, index, barClose, smoothed, upperVal, lowerVal);
                }
            }
            
            // SELL SIGNAL: Bar touched upper envelope AND EMA crossed below smoothed in last 10 bars
            if (trendConfirmedSell && barHigh >= upperVal)
            {
                Print($"[DIRECT] Bar {index} touched upper envelope (barHigh={barHigh:F5}, upper={upperVal:F5})");
                
                // Look back up to 10 bars for recent EMA cross
                bool foundRecentCross = false;
                int crossBar = -1;
                
                for (int lookback = 1; lookback <= 10 && index - lookback >= 1; lookback++)
                {
                    int checkIndex = index - lookback;
                    
                    // Safety: validate array bounds
                    if (checkIndex >= emaArray.Length || checkIndex - 1 < 0 || checkIndex >= smoothedCore.Length)
                        break;
                    
                    double emaOld = emaArray[checkIndex - 1];
                    double emaNew = emaArray[checkIndex];
                    double smoothOld = smoothedCore[checkIndex - 1];
                    double smoothNew = smoothedCore[checkIndex];
                    
                    bool crossedBelow = emaOld >= smoothOld && emaNew < smoothNew;
                    
                    if (crossedBelow)
                    {
                        foundRecentCross = true;
                        crossBar = checkIndex;
                        Print($"[DIRECT] Found EMA cross below at bar {checkIndex} ({lookback} bars ago)");
                        break;
                    }
                }
                
                if (foundRecentCross)
                {
                    Print($"✅ SELL SIGNAL: Touch at {index} + Cross at {crossBar}");
                    
                    // Check entry filters
                    if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out string filterReason, out double envWidthPips, out double slopePips, out double spreadPips))
                    {
                        Print($"❌ SELL BLOCKED: {filterReason}");
                        MarkSignalFilterBlocked(filterReason);
                        return;
                    }
                    
                    Print($"✅ All filters passed - executing SELL trade");
                    ExecuteTrade(TradeType.Sell, index, barClose, smoothed, upperVal, lowerVal);
                }
            }
        }

        private void CheckActiveEnvelopeTouch(int index, double smoothed, double upperVal, double lowerVal, bool trendConfirmedBuy, bool trendConfirmedSell)
        {
            // Reclaim confirmation requires a bar close, so we disable OnTick entries when enabled.
            if (RequireReclaimConfirmation)
                return;

// Prevent trading on same bar as previous trade
            if (lastTradeBarIndex == index)
                return;


            if (StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine)
                return;

            // Route entry engine
            if (StrategyMode == StrategyModeEnum.CrossRetest)
            {
                CheckForEntryCrossRetest(index, smoothed, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell);
                return;
            }

            double currentBid = Symbol.Bid;
            double currentAsk = Symbol.Ask;
            
            // Check if we're in a buy monitoring window (cross within last 10 bars)
            if (lastBuyCrossBar >= 0 && index - lastBuyCrossBar <= 10 && trendConfirmedBuy)
            {
                if (currentBid <= lowerVal)
                {
                    int barsAgo = index - lastBuyCrossBar;
                    Print($"  ✅ BUY SIGNAL (OnTick Active Monitor): Cross was {barsAgo} bars ago, LiveBid={currentBid:F5} touched lower={lowerVal:F5}");
                    
// Entry filters
string filterReason;
double envWidthPips, slopePips, spreadPips;
if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out filterReason, out envWidthPips, out slopePips, out spreadPips))
{
    MarkSignalFilterBlocked(filterReason);
    Print($"[FILTER] BUY blocked (OnTick): {filterReason} (EnvWidth={envWidthPips:F1}p, Slope={slopePips:F2}p/bar, Spread={spreadPips:F2}p)");
    return;
}

ExecuteTrade(TradeType.Buy, index, currentBid, smoothed, upperVal, lowerVal);
                    lastBuyCrossBar = -1; // Reset to prevent multiple entries
                    // removed ticksSinceBuyCross
                }
            }
            
            // Check if we're in a sell monitoring window (cross within last 10 bars)
            if (lastSellCrossBar >= 0 && index - lastSellCrossBar <= 10 && trendConfirmedSell)
            {
                if (currentAsk >= upperVal)
                {
                    int barsAgo = index - lastSellCrossBar;
                    Print($"  ✅ SELL SIGNAL (OnTick Active Monitor): Cross was {barsAgo} bars ago, LiveAsk={currentAsk:F5} touched upper={upperVal:F5}");
                    
// Entry filters
string filterReason;
double envWidthPips, slopePips, spreadPips;
if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out filterReason, out envWidthPips, out slopePips, out spreadPips))
{
    MarkSignalFilterBlocked(filterReason);
    Print($"[FILTER] SELL blocked (OnTick): {filterReason} (EnvWidth={envWidthPips:F1}p, Slope={slopePips:F2}p/bar, Spread={spreadPips:F2}p)");
    return;
}

ExecuteTrade(TradeType.Sell, index, currentAsk, smoothed, upperVal, lowerVal);
                    lastSellCrossBar = -1; // Reset to prevent multiple entries
                    // removed ticksSinceSellCross
                }
            }
        }

        #endregion

        #region Entry Logic

        private void CheckForEntry(int index, double smoothed, double upperVal, double lowerVal,
                                   bool trendConfirmedBuy, bool trendConfirmedSell)
        {
            // This method is now primarily a fallback check at bar close
            // The main entry logic is handled by OnTick active monitoring
            
            if (index < 2)
                return;
                
            // Prevent trading on same bar as previous trade
            if (lastTradeBarIndex == index)
                return;

            if (StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine)
            {
                CheckForEntryAdaptive(index, smoothed, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell);
                return;
            }


            double currentEma = emaArray[index];
            double prevEma = emaArray[index - 1];
            double prevSmoothed = smoothedCore[index - 1];

            bool emaCrossedAbove = prevEma <= prevSmoothed && currentEma > smoothed;
            bool emaCrossedBelow = prevEma >= prevSmoothed && currentEma < smoothed;

            // Use CURRENT LIVE PRICE
            double currentBid = Symbol.Bid;
            double currentAsk = Symbol.Ask;

            // Fallback check: If we somehow missed it in OnTick, catch it here
            // This happens when bar close coincides with envelope touch
            
            // Check lookback for recent EMA cross + current envelope touch
            bool recentBuyCross = false;
            bool recentSellCross = false;
            
            for (int lookback = 0; lookback <= EmaCrossLookback && index - lookback >= 1; lookback++)
            {
                int checkIndex = index - lookback;
                double emaOld = emaArray[checkIndex - 1];
                double emaNew = emaArray[checkIndex];
                double smoothOld = smoothedCore[checkIndex - 1];
                double smoothNew = smoothedCore[checkIndex];
                
                if (!recentBuyCross && emaOld <= smoothOld && emaNew > smoothNew)
                    recentBuyCross = true;
                    
                if (!recentSellCross && emaOld >= smoothOld && emaNew < smoothNew)
                    recentSellCross = true;
            }

            
// BUY condition: recent cross + touching lower envelope (optionally "reclaim" confirmation)
bool buyTouch = workingBars.LowPrices[index] <= lowerVal;
bool buyReclaim = IsReclaimBuy(index, lowerVal);

bool buyTrigger = trendConfirmedBuy && recentBuyCross && (RequireReclaimConfirmation ? buyReclaim : buyTouch);

if (buyTrigger)
{

                
// Entry filters
string filterReason;
double envWidthPips, slopePips, spreadPips;
if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out filterReason, out envWidthPips, out slopePips, out spreadPips))
{
    MarkSignalFilterBlocked(filterReason);
    Print($"[FILTER] BUY blocked (OnBar): {filterReason} (EnvWidth={envWidthPips:F1}p, Slope={slopePips:F2}p/bar, Spread={spreadPips:F2}p)");
    return;
}

Print($"  ✅ BUY SIGNAL (OnBar Fallback): Recent EMA cross, LiveBid={currentBid:F5} at lower={lowerVal:F5}");
ExecuteTrade(TradeType.Buy, index, currentBid, smoothed, upperVal, lowerVal);
}

            
// SELL condition: recent cross + touching upper envelope (optionally "reclaim" confirmation)
bool sellTouch = workingBars.HighPrices[index] >= upperVal;
bool sellReclaim = IsReclaimSell(index, upperVal);

bool sellTrigger = trendConfirmedSell && recentSellCross && (RequireReclaimConfirmation ? sellReclaim : sellTouch);

if (sellTrigger)
{

                
// Entry filters
string filterReason;
double envWidthPips, slopePips, spreadPips;
if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out filterReason, out envWidthPips, out slopePips, out spreadPips))
{
    MarkSignalFilterBlocked(filterReason);
    Print($"[FILTER] SELL blocked (OnBar): {filterReason} (EnvWidth={envWidthPips:F1}p, Slope={slopePips:F2}p/bar, Spread={spreadPips:F2}p)");
    return;
}

Print($"  ✅ SELL SIGNAL (OnBar Fallback): Recent EMA cross, LiveAsk={currentAsk:F5} at upper={upperVal:F5}");
ExecuteTrade(TradeType.Sell, index, currentAsk, smoothed, upperVal, lowerVal);
}
        }

        #endregion

        
        
        private void CheckForEntryAdaptive(int index, double smoothed, double upperVal, double lowerVal,
                                           bool trendConfirmedBuy, bool trendConfirmedSell)
        {
            // Update regime on each bar
            UpdateAdaptiveRegime(index, smoothed, upperVal, lowerVal);

            // v25: Update chop lock after regime update
            UpdateChopLock(currentRegime);

            // v25: Check chop lock FIRST
            if (IsChopLocked())
            {
                Print($"[v25 CHOP_LOCK] Entry blocked - cooldown active");
                return;
            }

            if (currentRegime == RegimeStateEnum.HighVol && BlockHighVolatilityRegime)
                return;

            // If we are in transition, we prefer to stand aside
            if (currentRegime == RegimeStateEnum.Transition)
                return;

            // v25: Trend Quality Score gate
            // v30: Use relaxed thresholds when UseV30RelaxedFilters is enabled
            if (EnableV25EntryGate)
            {
                double ts = TrendScore();
                bool isTrendRegime = (currentRegime == RegimeStateEnum.TrendUp || currentRegime == RegimeStateEnum.TrendDown);
                double effectiveTrendScoreMin = GetEffectiveTrendScoreMin();
                
                if (isTrendRegime && ts < effectiveTrendScoreMin)
                {
                    Print($"[v25 TREND_SCORE] Entry blocked - TrendScore={ts:F2} < {effectiveTrendScoreMin:F2}");
                    return;
                }
            }

            // Common cross detection (same logic as legacy)
            double currentEma = emaArray[index];
            double prevEma = emaArray[index - 1];
            double prevSmoothed = smoothedCore[index - 1];

            bool emaCrossedAbove = prevEma <= prevSmoothed && currentEma > smoothed;
            bool emaCrossedBelow = prevEma >= prevSmoothed && currentEma < smoothed;

            bool recentBuyCross = emaCrossedAbove;
            bool recentSellCross = emaCrossedBelow;

            for (int i = 1; i <= EmaCrossLookback && index - i >= 1; i++)
            {
                double emaNow = emaArray[index - i];
                double emaPrev = emaArray[index - i - 1];
                double smoothNow = smoothedCore[index - i];
                double smoothPrev = smoothedCore[index - i - 1];

                if (emaPrev <= smoothPrev && emaNow > smoothNow)
                    recentBuyCross = true;

                if (emaPrev >= smoothPrev && emaNow < smoothNow)
                    recentSellCross = true;
            }
            
            // LOG ALL SIGNALS (before any filtering)
            double atrVal = (atr != null && index < atr.Result.Count) ? atr.Result[index] / Symbol.PipSize : 0;
            double adxVal = (adx != null && index < adx.ADX.Count) ? adx.ADX[index] : 0;
            double envWidth = (upperVal - lowerVal) / Symbol.PipSize;
            
            if (recentBuyCross)
            {
                var signal = new SignalRecord
                {
                    Time = Server.Time,
                    SignalType = "BUY_CROSS",
                    Regime = currentRegime,
                    BarIndex = index,
                    ATR = atrVal,
                    ADX = adxVal,
                    EnvelopeWidth = envWidth,
                    WasBlocked = false,
                    WasExecuted = false
                };
                allSignals.Add(signal);
            }
            
            if (recentSellCross)
            {
                var signal = new SignalRecord
                {
                    Time = Server.Time,
                    SignalType = "SELL_CROSS",
                    Regime = currentRegime,
                    BarIndex = index,
                    ATR = atrVal,
                    ADX = adxVal,
                    EnvelopeWidth = envWidth,
                    WasBlocked = false,
                    WasExecuted = false
                };
                allSignals.Add(signal);
            }

            // Range entries: outside -> inside reclaim
            if (currentRegime == RegimeStateEnum.Range)
            {
                // Priority 3: Optional disable range trades (low frequency + complexity)
                if (!EnableRangeTrades)
                {
                    if (recentBuyCross || recentSellCross)
                        MarkSignalBlocked("RANGE_TRADES_DISABLED");
                    return;
                }

                if (index < 3)
                    return;

                double prevUpper = upperArray[index - 1];
                double prevLower = lowerArray[index - 1];
                double prevClose = workingBars.ClosePrices[index - 1];
                double curClose = workingBars.ClosePrices[index];

                bool buyReclaim = prevClose < prevLower && curClose > lowerVal;
                bool sellReclaim = prevClose > prevUpper && curClose < upperVal;

                // Extra sanity: require wick beyond band at least once
                bool buyWick = workingBars.LowPrices[index - 1] < prevLower || workingBars.LowPrices[index] < lowerVal;
                bool sellWick = workingBars.HighPrices[index - 1] > prevUpper || workingBars.HighPrices[index] > upperVal;

                if (buyReclaim && buyWick)
                {
                    string reason;
                    if (!PassesRangeFilters(index, upperVal, lowerVal, out reason))
                    {
                        LogBlocked("RANGE_BUY", reason, index, smoothed, upperVal, lowerVal);
                        return;
                    }

                    // v29: VCE check for range entries
                    string vceBlockReason;
                    if (ShouldVCEBlockEntry(index, TradeType.Buy, smoothed, upperVal, lowerVal, out vceBlockReason))
                    {
                        LogBlocked("RANGE_BUY", vceBlockReason, index, smoothed, upperVal, lowerVal);
                        return;
                    }

                    ExecuteTrade(TradeType.Buy, index, Symbol.Ask, smoothed, upperVal, lowerVal);
                }
                else if (sellReclaim && sellWick)
                {
                    string reason;
                    if (!PassesRangeFilters(index, upperVal, lowerVal, out reason))
                    {
                        LogBlocked("RANGE_SELL", reason, index, smoothed, upperVal, lowerVal);
                        return;
                    }

                    // v29: VCE check for range entries
                    string vceBlockReason;
                    if (ShouldVCEBlockEntry(index, TradeType.Sell, smoothed, upperVal, lowerVal, out vceBlockReason))
                    {
                        LogBlocked("RANGE_SELL", vceBlockReason, index, smoothed, upperVal, lowerVal);
                        return;
                    }

                    ExecuteTrade(TradeType.Sell, index, Symbol.Bid, smoothed, upperVal, lowerVal);
                }

                return;
            }

            // Trend entries: trade only in regime direction with pullback zone logic
            // In adaptive mode, the regime confirmation already validates the trend
            // so we trust the regime state instead of requiring instantaneous slope confirmation
            if (currentRegime == RegimeStateEnum.TrendUp)
            {
                // Block counter-trend trades (unless RegimeGateMode allows them through)
                if (recentSellCross)
                {
                    MarkSignalBlocked("WRONG_REGIME_TrendUp_blocks_SELL");
                    // v30: In LogOnly/LogPlusVCE modes, allow the trade but log it as "would block"
                    if (RegimeGateMode == RegimeGateModeEnum.LogOnly || RegimeGateMode == RegimeGateModeEnum.LogPlusVCE)
                    {
                        // Allow the sell signal to proceed - process it even though regime says block
                        ProcessCounterTrendEntry(TradeType.Sell, index, Symbol.Bid, smoothed, upperVal, lowerVal, true);
                        return; // v30: Return after processing counter-trend to avoid falling through
                    }
                }
                
                if (!recentBuyCross)
                {
                    return;
                }

                // Pullback zone: require price to dip into X% of [smooth -> lower band] zone
                // If TrendPullbackZonePct == 0, pullback filter is DISABLED (always passes)
                if (TrendPullbackZonePct > 0)
                {
                    double zone = Math.Abs(smoothed - lowerVal);
                    double threshold = smoothed - zone * TrendPullbackZonePct;
                    bool pullback = workingBars.LowPrices[index] <= threshold;

                    if (!pullback)
                    {
                        if (recentBuyCross)
                            MarkSignalBlocked("NO_PULLBACK_TO_ZONE");
                        return;
                    }
                }

                // Log setup found
                long traceId = 0;
                if (traceLogger != null && TraceLevel >= 2)
                {
                    traceId = NewTraceId();
                    double atrVal2 = (atr != null && index < atr.Result.Count) ? atr.Result[index] / Symbol.PipSize : 0;
                    double adxVal2 = (adx != null && index < adx.ADX.Count) ? adx.ADX[index] : 0;
                    double envWidthPips = (upperVal - lowerVal) / Symbol.PipSize;
                    double slopePips = 0;
                    if (index >= 1 && index < smoothedCore.Length)
                        slopePips = Math.Abs(smoothedCore[index] - smoothedCore[index - 1]) / Symbol.PipSize;
                    
                    traceLogger.Log(
                        Server.Time, Symbol.Name, workingTimeframe, index, "SETUP_FOUND", traceId, 0,
                        currentRegime, 0, adxVal2, atrVal2, envWidthPips, 0, slopePips, 0, "",
                        "BUY", "TREND_PULLBACK", smoothed / Symbol.PipSize, Symbol.Ask / Symbol.PipSize, 0, 0, 0,
                        "", 0, "", 0, 0, 0, 0, 0,
                        0, 0, 0, 0, 0, 0, 0,
                        "", 0, 0, ""
                    );
                }

                string filterReason;
                double envWidthPips2, slopePips2, spreadPips;
                if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out filterReason, out envWidthPips2, out slopePips2, out spreadPips))
                {
                    MarkSignalFilterBlocked(filterReason);
                    LogBlocked("TREND_BUY", filterReason, index, smoothed, upperVal, lowerVal);
                    
                    // Log entry blocked
                    if (traceLogger != null && TraceLevel >= 2 && traceId > 0)
                    {
                        traceLogger.Log(
                            Server.Time, Symbol.Name, workingTimeframe, index, "ENTRY_BLOCKED", traceId, 0,
                            currentRegime, 0, 0, 0, 0, 0, 0, 0, "",
                            "BUY", "", 0, 0, 0, 0, 0,
                            "", 0, "", 0, 0, 0, 0, 0,
                            0, 0, 0, 0, 0, 0, 0,
                            filterReason, 0, 0, ""
                        );
                    }
                    return;
                }

                // v29: VCE check - veto high-risk entries
                string vceBlockReason;
                if (ShouldVCEBlockEntry(index, TradeType.Buy, smoothed, upperVal, lowerVal, out vceBlockReason))
                {
                    MarkSignalFilterBlocked(vceBlockReason);
                    LogBlocked("TREND_BUY", vceBlockReason, index, smoothed, upperVal, lowerVal);
                    return;
                }

                ExecuteTrade(TradeType.Buy, index, Symbol.Ask, smoothed, upperVal, lowerVal, traceId);
                return;
            }

            if (currentRegime == RegimeStateEnum.TrendDown)
            {
                // Block counter-trend trades (unless RegimeGateMode allows them through)
                if (recentBuyCross)
                {
                    MarkSignalBlocked("WRONG_REGIME_TrendDown_blocks_BUY");
                    // v30: In LogOnly/LogPlusVCE modes, allow the trade but log it as "would block"
                    if (RegimeGateMode == RegimeGateModeEnum.LogOnly || RegimeGateMode == RegimeGateModeEnum.LogPlusVCE)
                    {
                        // Allow the buy signal to proceed - process it even though regime says block
                        ProcessCounterTrendEntry(TradeType.Buy, index, Symbol.Ask, smoothed, upperVal, lowerVal, true);
                        return; // v30: Return after processing counter-trend to avoid falling through
                    }
                }
                
                if (!recentSellCross)
                {
                    return;
                }

                // Pullback zone: require price to spike into X% of [smooth -> upper band] zone
                // If TrendPullbackZonePct == 0, pullback filter is DISABLED (always passes)
                if (TrendPullbackZonePct > 0)
                {
                    double zone = Math.Abs(upperVal - smoothed);
                    double threshold = smoothed + zone * TrendPullbackZonePct;
                    bool pullback = workingBars.HighPrices[index] >= threshold;

                    if (!pullback)
                    {
                        if (recentSellCross)
                            MarkSignalBlocked("NO_PULLBACK_TO_ZONE");
                        return;
                    }
                }

                // Log setup found
                long traceId = 0;
                if (traceLogger != null && TraceLevel >= 2)
                {
                    traceId = NewTraceId();
                    double atrVal3 = (atr != null && index < atr.Result.Count) ? atr.Result[index] / Symbol.PipSize : 0;
                    double adxVal3 = (adx != null && index < adx.ADX.Count) ? adx.ADX[index] : 0;
                    double envWidthPips = (upperVal - lowerVal) / Symbol.PipSize;
                    double slopePips = 0;
                    if (index >= 1 && index < smoothedCore.Length)
                        slopePips = Math.Abs(smoothedCore[index] - smoothedCore[index - 1]) / Symbol.PipSize;
                    
                    traceLogger.Log(
                        Server.Time, Symbol.Name, workingTimeframe, index, "SETUP_FOUND", traceId, 0,
                        currentRegime, 0, adxVal3, atrVal3, envWidthPips, 0, slopePips, 0, "",
                        "SELL", "TREND_PULLBACK", smoothed / Symbol.PipSize, Symbol.Bid / Symbol.PipSize, 0, 0, 0,
                        "", 0, "", 0, 0, 0, 0, 0,
                        0, 0, 0, 0, 0, 0, 0,
                        "", 0, 0, ""
                    );
                }

                string filterReason;
                double envWidthPips2, slopePips2, spreadPips;
                if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out filterReason, out envWidthPips2, out slopePips2, out spreadPips))
                {
                    MarkSignalFilterBlocked(filterReason);
                    LogBlocked("TREND_SELL", filterReason, index, smoothed, upperVal, lowerVal);
                    
                    // Log entry blocked
                    if (traceLogger != null && TraceLevel >= 2 && traceId > 0)
                    {
                        traceLogger.Log(
                            Server.Time, Symbol.Name, workingTimeframe, index, "ENTRY_BLOCKED", traceId, 0,
                            currentRegime, 0, 0, 0, 0, 0, 0, 0, "",
                            "SELL", "", 0, 0, 0, 0, 0,
                            "", 0, "", 0, 0, 0, 0, 0,
                            0, 0, 0, 0, 0, 0, 0,
                            filterReason, 0, 0, ""
                        );
                    }
                    return;
                }

                // v29: VCE check - veto high-risk entries
                string vceBlockReason;
                if (ShouldVCEBlockEntry(index, TradeType.Sell, smoothed, upperVal, lowerVal, out vceBlockReason))
                {
                    MarkSignalFilterBlocked(vceBlockReason);
                    LogBlocked("TREND_SELL", vceBlockReason, index, smoothed, upperVal, lowerVal);
                    return;
                }

                ExecuteTrade(TradeType.Sell, index, Symbol.Bid, smoothed, upperVal, lowerVal, traceId);
                return;
            }
        }

        private bool PassesRangeFilters(int index, double upperVal, double lowerVal, out string reason)
        {
            reason = "";

            // Spread check
            double spreadPips = GetSpreadPips();
            if (spreadPips > MaxSpreadPips)
            {
                reason = $"Spread too high ({spreadPips:F2} > {MaxSpreadPips:F2})";
                return false;
            }

            // Envelope width sanity
            double envWidthPips = (upperVal - lowerVal) / Symbol.PipSize;
            if (envWidthPips < MinEnvelopeWidthPips)
            {
                reason = $"Envelope too tight ({envWidthPips:F1} < {MinEnvelopeWidthPips:F1})";
                return false;
            }

            // ATR spike sanity (avoid news bursts)
            if (atr != null && atrSma != null && index < atr.Result.Count && index < atrSma.Result.Count)
            {
                double atrVal = atr.Result[index];
                double atrS = atrSma.Result[index];
                if (atrS > 0)
                {
                    double ratio = atrVal / atrS;
                    if (ratio > MaxAtrSpikeRatio)
                    {
                        reason = $"ATR spike ({ratio:F2} > {MaxAtrSpikeRatio:F2})";
                        return false;
                    }
                }
            }

            // Optional: ADX must be low-ish to confirm range
            if (EnableAdxFilter && adx != null && index < adx.ADX.Count)
            {
                double adxVal = adx.ADX[index];
                if (adxVal > RegimeRangeAdxMax + 4.0) // small buffer
                {
                    reason = $"ADX not low enough for range ({adxVal:F1})";
                    return false;
                }
            }

            return true;
        }

        
        private void LogBlocked(string tag, string reason, int index, double smoothed, double upperVal, double lowerVal)
        {
            if (!BacktestLoggingEnabled)
                return;

            Print($"[BLOCKED:{tag}] {reason} | Regime={currentRegime} | Bid={Symbol.Bid:F2} Mid={smoothed:F2} U={upperVal:F2} L={lowerVal:F2}");
        }



        


#region Cross + Retest (Option A) Logic

        private void DetectCrossRetestWindows(int index)
        {
            if (StrategyMode != StrategyModeEnum.CrossRetest)
                return;

            if (index < 2)
                return;

            double emaNow = emaArray[index];
            double emaPrev = emaArray[index - 1];
            double smoothNow = smoothedCore[index];
            double smoothPrev = smoothedCore[index - 1];

            bool crossUp = emaPrev <= smoothPrev && emaNow > smoothNow;
            bool crossDown = emaPrev >= smoothPrev && emaNow < smoothNow;

            if (crossUp)
            {
                lastBuyCrossBar = index;
                buyRetestSeen = false;
                buyRetestSeenBar = -1;
                // reset opposite window to avoid fighting flip
                lastSellCrossBar = -1;
                sellRetestSeen = false;
                sellRetestSeenBar = -1;
                Print($"[CrossRetest] BUY CROSS at bar {index}");
            }
            else if (crossDown)
            {
                lastSellCrossBar = index;
                sellRetestSeen = false;
                sellRetestSeenBar = -1;
                lastBuyCrossBar = -1;
                buyRetestSeen = false;
                buyRetestSeenBar = -1;
                Print($"[CrossRetest] SELL CROSS at bar {index}");
            }

            // Expire windows
            if (lastBuyCrossBar >= 0 && (index - lastBuyCrossBar) > CrossMonitorBars)
            {
                lastBuyCrossBar = -1;
                buyRetestSeen = false;
                buyRetestSeenBar = -1;
            }
            if (lastSellCrossBar >= 0 && (index - lastSellCrossBar) > CrossMonitorBars)
            {
                lastSellCrossBar = -1;
                sellRetestSeen = false;
                sellRetestSeenBar = -1;
            }
        }

        private bool AppliesRetestRequirement(bool smoothRetest, bool envRetest)
        {
            switch (RetestRequirement)
            {
                case RetestRequirementEnum.SmoothOnly: return smoothRetest;
                case RetestRequirementEnum.EnvelopeOnly: return envRetest;
                case RetestRequirementEnum.Either: return smoothRetest || envRetest;
                case RetestRequirementEnum.Both: return smoothRetest && envRetest;
                default: return smoothRetest;
            }
        }

        private void CheckForEntryCrossRetest(int index, double smoothed, double upperVal, double lowerVal,
                                              bool trendConfirmedBuy, bool trendConfirmedSell)
        {
            if (index < 2)
                return;

            // We enter ONLY after a cross, within a window, after a retest is seen, and then confirmation occurs.
            bool inBuyWindow = (lastBuyCrossBar >= 0 && index > lastBuyCrossBar && (index - lastBuyCrossBar) <= CrossMonitorBars);
            bool inSellWindow = (lastSellCrossBar >= 0 && index > lastSellCrossBar && (index - lastSellCrossBar) <= CrossMonitorBars);

            if (!inBuyWindow && !inSellWindow)
                return;

            double envWidth = Math.Abs(upperVal - lowerVal);
            double smoothBuffer = RetestSmoothBufferPips * Symbol.PipSize;

            double low = workingBars.LowPrices[index];
            double high = workingBars.HighPrices[index];
            double close = workingBars.ClosePrices[index];
            double open = workingBars.OpenPrices[index];

            // Retest conditions (latch them across the window)
            bool retestSmoothBuy = low <= (smoothed - smoothBuffer);
            bool retestSmoothSell = high >= (smoothed + smoothBuffer);

            bool retestEnvBuy = false;
            bool retestEnvSell = false;

            if (envWidth > 0)
            {
                // proximity band measured from the envelope toward the middle
                double buyThreshold = lowerVal + (envWidth * RetestEnvelopeProximityPct);
                double sellThreshold = upperVal - (envWidth * RetestEnvelopeProximityPct);

                retestEnvBuy = low <= buyThreshold;
                retestEnvSell = high >= sellThreshold;
            }

            bool buyRetestThisBar = AppliesRetestRequirement(retestSmoothBuy, retestEnvBuy);
            bool sellRetestThisBar = AppliesRetestRequirement(retestSmoothSell, retestEnvSell);

            if (inBuyWindow && buyRetestThisBar && !buyRetestSeen)
            {
                buyRetestSeen = true;
                buyRetestSeenBar = index;
                Print($"[CrossRetest] BUY retest seen at bar {index}");
            }

            if (inSellWindow && sellRetestThisBar && !sellRetestSeen)
            {
                sellRetestSeen = true;
                sellRetestSeenBar = index;
                Print($"[CrossRetest] SELL retest seen at bar {index}");
            }

            double closeBuffer = EntryCloseBufferPips * Symbol.PipSize;

            // Confirmation (can happen on a later bar than the retest)
            bool buyConfirm = close >= (smoothed + closeBuffer);
            bool sellConfirm = close <= (smoothed - closeBuffer);

            if (RequireEntryCandleDirection)
            {
                bool bull = close > open;
                bool bear = close < open;
                if (inBuyWindow && !bull) buyConfirm = false;
                if (inSellWindow && !bear) sellConfirm = false;
            }

            // BUY entry
            if (inBuyWindow && trendConfirmedBuy && buyRetestSeen && buyConfirm)
            {
                // Optional: ensure confirm happens after retest, not before
                if (buyRetestSeenBar >= 0 && index < buyRetestSeenBar)
                    return;

                string filterReason;
                double envWidthPips, slopePips, spreadPips;
                if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell,
                                        out filterReason, out envWidthPips, out slopePips, out spreadPips))
                {
                    MarkSignalFilterBlocked(filterReason);
                    Print($"[CrossRetest] BUY blocked: {filterReason}");
                    return;
                }

                ExecuteTrade(TradeType.Buy, index, Symbol.Ask, smoothed, upperVal, lowerVal);

                // Reset window
                lastBuyCrossBar = -1;
                buyRetestSeen = false;
                buyRetestSeenBar = -1;
                lastTradeBarIndex = index;
                return;
            }

            // SELL entry
            if (inSellWindow && trendConfirmedSell && sellRetestSeen && sellConfirm)
            {
                if (sellRetestSeenBar >= 0 && index < sellRetestSeenBar)
                    return;

                string filterReason;
                double envWidthPips, slopePips, spreadPips;
                if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell,
                                        out filterReason, out envWidthPips, out slopePips, out spreadPips))
                {
                    MarkSignalFilterBlocked(filterReason);
                    Print($"[CrossRetest] SELL blocked: {filterReason}");
                    return;
                }

                ExecuteTrade(TradeType.Sell, index, Symbol.Bid, smoothed, upperVal, lowerVal);

                lastSellCrossBar = -1;
                sellRetestSeen = false;
                sellRetestSeenBar = -1;
                lastTradeBarIndex = index;
                return;
            }
        }

        #endregion
#region Exit Logic

        private void CheckForExit(int index, double smoothed, double upperVal, double lowerVal)
        {
            if (index < 2 || Positions.Count == 0)
                return;

            // Priority 4: Update MAE/MFE for all open positions
            UpdatePositionMetrics();

            double currentEma = emaArray[index];
            double prevEma = emaArray[index - 1];
            double prevSmoothed = smoothedCore[index - 1];

            bool emaCrossedAbove = prevEma <= prevSmoothed && currentEma > smoothed;
            bool emaCrossedBelow = prevEma >= prevSmoothed && currentEma < smoothed;

            double currentPrice = Symbol.Bid;

            foreach (var position in Positions.ToList())
            {
                if (!IsOurPosition(position))
                    continue;

                // Skip range positions - they are managed by ManageAdaptivePositions
                if (StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine && IsRangePosition(position))
                    continue;


                // Early invalidation exit: kill the "falling knife" trades before they become full SL hits.
                // Only applies early in the trade and before any fib level has been hit.
                if (EnableEarlyInvalidationExit && positionOpenBarIndex.ContainsKey(position.Id))
                {
                    int barsInTrade = index - positionOpenBarIndex[position.Id];
                    int fibsHit = fibLevelsHit.ContainsKey(position.Id) ? fibLevelsHit[position.Id] : 0;

                    if (barsInTrade >= 0 && barsInTrade <= EarlyInvalidationBars && fibsHit == 0)
                    {
                        double buffer = InvalidationBandBufferPips * Symbol.PipSize;
                        double barClose = workingBars.ClosePrices[index];
                        double u = upperArray[index];
                        double l = lowerArray[index];

                        if (position.TradeType == TradeType.Buy && barClose < (l - buffer) && position.NetProfit < 0)
                        {
                            forcedCloseReasons[position.Id] = "EARLY_INVALIDATION_BUY";
                            Print($"[EARLY EXIT] BUY invalidated: Close {barClose:F5} < lower {l:F5} (buf {InvalidationBandBufferPips:F1}p)");
                            ClosePosition(position);
                            continue;
                        }

                        if (position.TradeType == TradeType.Sell && barClose > (u + buffer) && position.NetProfit < 0)
                        {
                            forcedCloseReasons[position.Id] = "EARLY_INVALIDATION_SELL";
                            Print($"[EARLY EXIT] SELL invalidated: Close {barClose:F5} > upper {u:F5} (buf {InvalidationBandBufferPips:F1}p)");
                            ClosePosition(position);
                            continue;
                        }
                    }
                }
                bool shouldClose = false;
                string exitReason = "";

                // EXIT MODE: EMA Cross Back
                if (ExitMode == ExitModeEnum.EMACrossBack || ExitMode == ExitModeEnum.Both)
                {
                    if (position.TradeType == TradeType.Buy && emaCrossedBelow)
                    {
                        shouldClose = true;
                        exitReason = "EMA crossed back below smoothed line";
                    }
                    else if (position.TradeType == TradeType.Sell && emaCrossedAbove)
                    {
                        shouldClose = true;
                        exitReason = "EMA crossed back above smoothed line";
                    }
                }

                // Execute exit
                if (shouldClose)
                {
                    Print($"🔵 EXIT SIGNAL: {exitReason} - Closing PID: {position.Id}");
                    ClosePosition(position);
                    CleanupPositionData(position.Id);
                }
            }
        }

        #endregion

        #region Fibonacci Level Management

        private void ManageAdaptivePositions(int index, double smoothed, double upperVal, double lowerVal)
        {
            foreach (var position in Positions)
            {
                if (!IsOurPosition(position))
                    continue;

                // Determine trade regime at entry (fallback from label)
                RegimeStateEnum entryRegime;
                if (!positionEntryRegime.TryGetValue(position.Id, out entryRegime))
                    entryRegime = IsRangePosition(position) ? RegimeStateEnum.Range : RegimeStateEnum.Transition;

                bool isRange = entryRegime == RegimeStateEnum.Range || IsRangePosition(position);

                if (isRange)
                {
                    ManageRangePosition(position, index, smoothed, upperVal, lowerVal);
                }
                else
                {
                    ManageTrendPosition(position, index);
                }
            }
        }

        private void ManageRangePosition(Position position, int index, double smoothed, double upperVal, double lowerVal)
        {
            // v25: Update MFE/MAE tracking
            UpdateV25MfeMae(position, index);

            // v25: Use regime-based time stop if enabled
            int timeStopBars = RangeMaxHoldBars;
            if (EnableV25RegimeExits)
            {
                RegimeStateEnum entryRegime;
                if (positionEntryRegime.TryGetValue(position.Id, out entryRegime))
                    timeStopBars = GetV25TimeStopBars(entryRegime);
            }

            // Time stop
            int openBar;
            if (positionOpenBarIndex.TryGetValue(position.Id, out openBar))
            {
                if (timeStopBars > 0 && index - openBar >= timeStopBars)
                {
                    LogEvent(position.Id, "V25_RANGE_TIME_STOP", $"Held {index - openBar} bars >= {timeStopBars}");
                    positionExitReason[position.Id] = "V25_TIME_STOP";
                    ClosePosition(position);
                    return;
                }
            }

            // Exit targets
            if (RangeExitAtMidline)
            {
                if (position.TradeType == TradeType.Buy && Symbol.Bid >= smoothed)
                {
                    LogEvent(position.Id, "RANGE_TP_MID", $"Bid {Symbol.Bid:F2} >= mid {smoothed:F2}");
                    ClosePosition(position);
                    return;
                }

                if (position.TradeType == TradeType.Sell && Symbol.Ask <= smoothed)
                {
                    LogEvent(position.Id, "RANGE_TP_MID", $"Ask {Symbol.Ask:F2} <= mid {smoothed:F2}");
                    ClosePosition(position);
                    return;
                }
            }
            else
            {
                if (position.TradeType == TradeType.Buy && Symbol.Bid >= upperVal)
                {
                    LogEvent(position.Id, "RANGE_TP_OPPOSITE", $"Bid {Symbol.Bid:F2} >= upper {upperVal:F2}");
                    ClosePosition(position);
                    return;
                }

                if (position.TradeType == TradeType.Sell && Symbol.Ask <= lowerVal)
                {
                    LogEvent(position.Id, "RANGE_TP_OPPOSITE", $"Ask {Symbol.Ask:F2} <= lower {lowerVal:F2}");
                    ClosePosition(position);
                    return;
                }
            }
        }

        private void ManageTrendPosition(Position position, int index)
        {
            // v25: Update MFE/MAE tracking
            UpdateV25MfeMae(position, index);

            // Priority 1: Check early invalidation first
            if (CheckEarlyInvalidation(position, index))
                return; // Position was closed

            // v25: Regime-based time stop for trend positions
            if (EnableV25RegimeExits && TrendTimeStopBars > 0)
            {
                int openBar;
                if (positionOpenBarIndex.TryGetValue(position.Id, out openBar))
                {
                    if (index - openBar >= TrendTimeStopBars)
                    {
                        LogEvent(position.Id, "V25_TREND_TIME_STOP", $"Held {index - openBar} bars >= {TrendTimeStopBars}");
                        positionExitReason[position.Id] = "V25_TREND_TIME_STOP";
                        ClosePosition(position);
                        return;
                    }
                }
            }

            // Move SL to BE after R, and partial at 1R
            double entryPrice;
            double originalSl;
            if (entryPrices.TryGetValue(position.Id, out entryPrice) && originalSL.TryGetValue(position.Id, out originalSl))
            {
                double risk = Math.Abs(entryPrice - originalSl);
                if (risk > 0)
                {
                    double oneR = entryPrice + (position.TradeType == TradeType.Buy ? risk : -risk);
                    
                    // v25: Use regime-based BE threshold
                    double beMultiplier = TrendMoveToBEAfterR;
                    if (EnableV25RegimeExits)
                    {
                        RegimeStateEnum entryRegime;
                        if (positionEntryRegime.TryGetValue(position.Id, out entryRegime))
                            beMultiplier = GetV25BeThreshold(entryRegime);
                    }
                    
                    double beTrigger = entryPrice + (position.TradeType == TradeType.Buy ? risk * beMultiplier : -risk * beMultiplier);

                    bool reached1R = (position.TradeType == TradeType.Buy) ? (Symbol.Bid >= oneR) : (Symbol.Ask <= oneR);
                    bool reachedBE = (position.TradeType == TradeType.Buy) ? (Symbol.Bid >= beTrigger) : (Symbol.Ask <= beTrigger);

                    if (TrendPartialAt1RPct > 0 && reached1R)
                    {
                        bool done;
                        if (!partial1RDone.TryGetValue(position.Id, out done) || !done)
                        {
                            long closeUnits = (long)Math.Round(position.VolumeInUnits * (TrendPartialAt1RPct / 100.0));
                            closeUnits = (long)Math.Max(Symbol.VolumeInUnitsMin, closeUnits);
                            closeUnits = (long)Symbol.NormalizeVolumeInUnits(closeUnits);

                            if (closeUnits < position.VolumeInUnits)
                            {
                                LogEvent(position.Id, "TREND_PARTIAL_1R", $"Close {TrendPartialAt1RPct:F0}% at 1R");
                                
                                // Trace logging: PARTIAL
                                if (traceLogger != null && TraceLevel >= 1)
                                {
                                    long traceId = GetTraceId(position.Id);
                                    if (traceId > 0)
                                    {
                                        traceLogger.Log(
                                            Server.Time, Symbol.Name, workingTimeframe, index, "PARTIAL", traceId, position.Id,
                                            currentRegime, 0, 0, 0, 0, 0, 0, 0, "",
                                            position.TradeType == TradeType.Buy ? "BUY" : "SELL", "", 0, 0, 0, 0, 0,
                                            "PARTIAL_1R", TrendPartialAt1RPct, "", 0, 0, 0, 0, closeUnits,
                                            0, 0, 0, 0, 0, 0, 0,
                                            "", 0, 0, $"Closed {TrendPartialAt1RPct:F0}% at 1R"
                                        );
                                    }
                                }
                                
                                ClosePosition(position, closeUnits);
                            }
                            partial1RDone[position.Id] = true;
                        }
                    }

                    if (reachedBE)
                    {
                        // Only tighten
                        double? currentSl = position.StopLoss;
                        double beSl = entryPrice; // simple BE
                        if (position.TradeType == TradeType.Buy)
                        {
                            if (!currentSl.HasValue || beSl > currentSl.Value)
                            {
                                ModifyPosition(position, beSl, position.TakeProfit);
                                LogEvent(position.Id, "TREND_SL_BE", $"SL -> BE {beSl:F2}");
                                
                                // Trace logging: SL_MOVE
                                if (traceLogger != null && TraceLevel >= 1)
                                {
                                    long traceId = GetTraceId(position.Id);
                                    if (traceId > 0)
                                    {
                                        traceLogger.Log(
                                            Server.Time, Symbol.Name, workingTimeframe, index, "SL_MOVE", traceId, position.Id,
                                            currentRegime, 0, 0, 0, 0, 0, 0, 0, "",
                                            position.TradeType == TradeType.Buy ? "BUY" : "SELL", "", 0, 0, beSl / Symbol.PipSize, 0, 0,
                                            "MOVE_TO_BE", 0, "", 0, beSl / Symbol.PipSize, 0, 0, 0,
                                            0, 0, 0, 0, 0, 0, 0,
                                            "", 0, 0, $"Moved SL to BE {beSl:F2}"
                                        );
                                    }
                                }
                            }
                        }
                        else
                        {
                            if (!currentSl.HasValue || beSl < currentSl.Value)
                            {
                                ModifyPosition(position, beSl, position.TakeProfit);
                                LogEvent(position.Id, "TREND_SL_BE", $"SL -> BE {beSl:F2}");
                                
                                // Trace logging: SL_MOVE
                                if (traceLogger != null && TraceLevel >= 1)
                                {
                                    long traceId = GetTraceId(position.Id);
                                    if (traceId > 0)
                                    {
                                        traceLogger.Log(
                                            Server.Time, Symbol.Name, workingTimeframe, index, "SL_MOVE", traceId, position.Id,
                                            currentRegime, 0, 0, 0, 0, 0, 0, 0, "",
                                            position.TradeType == TradeType.Buy ? "BUY" : "SELL", "", 0, 0, beSl / Symbol.PipSize, 0, 0,
                                            "MOVE_TO_BE", 0, "", 0, beSl / Symbol.PipSize, 0, 0, 0,
                                            0, 0, 0, 0, 0, 0, 0,
                                            "", 0, 0, $"Moved SL to BE {beSl:F2}"
                                        );
                                    }
                                }
                            }
                        }
                    }
                }
            }

            if (!TrendUseChandelierTrail)
                return;

            if (atr == null || index < 2)
                return;

            int start = Math.Max(0, index - TrailLookbackBars + 1);
            double atrVal = atr.Result[index];

            if (atrVal <= 0)
                return;

            if (position.TradeType == TradeType.Buy)
            {
                double highest = double.MinValue;
                for (int i = start; i <= index; i++)
                    highest = Math.Max(highest, workingBars.HighPrices[i]);

                double newSl = highest - atrVal * TrailAtrMult;
                double? curSl = position.StopLoss;

                if (!curSl.HasValue || newSl > curSl.Value)
                {
                    // Don't set SL above current bid
                    newSl = Math.Min(newSl, Symbol.Bid - Symbol.PipSize);
                    ModifyPosition(position, newSl, position.TakeProfit);
                    LogEvent(position.Id, "TREND_TRAIL", $"Chandelier SL {newSl:F2}");
                    
                    // Trace logging: SL_MOVE
                    if (traceLogger != null && TraceLevel >= 1)
                    {
                        long traceId = GetTraceId(position.Id);
                        if (traceId > 0)
                        {
                            traceLogger.Log(
                                Server.Time, Symbol.Name, workingTimeframe, index, "SL_MOVE", traceId, position.Id,
                                currentRegime, 0, 0, 0, 0, 0, 0, 0, "",
                                "BUY", "", 0, 0, newSl / Symbol.PipSize, 0, 0,
                                "CHANDELIER_TRAIL", 0, "", 0, newSl / Symbol.PipSize, 0, 0, 0,
                                0, 0, 0, 0, 0, 0, 0,
                                "", 0, 0, $"Chandelier trail SL {newSl:F2}"
                            );
                        }
                    }
                }
            }
            else
            {
                double lowest = double.MaxValue;
                for (int i = start; i <= index; i++)
                    lowest = Math.Min(lowest, workingBars.LowPrices[i]);

                double newSl = lowest + atrVal * TrailAtrMult;
                double? curSl = position.StopLoss;

                if (!curSl.HasValue || newSl < curSl.Value)
                {
                    newSl = Math.Max(newSl, Symbol.Ask + Symbol.PipSize);
                    ModifyPosition(position, newSl, position.TakeProfit);
                    LogEvent(position.Id, "TREND_TRAIL", $"Chandelier SL {newSl:F2}");
                    
                    // Trace logging: SL_MOVE
                    if (traceLogger != null && TraceLevel >= 1)
                    {
                        long traceId = GetTraceId(position.Id);
                        if (traceId > 0)
                        {
                            traceLogger.Log(
                                Server.Time, Symbol.Name, workingTimeframe, index, "SL_MOVE", traceId, position.Id,
                                currentRegime, 0, 0, 0, 0, 0, 0, 0, "",
                                "SELL", "", 0, 0, newSl / Symbol.PipSize, 0, 0,
                                "CHANDELIER_TRAIL", 0, "", 0, newSl / Symbol.PipSize, 0, 0, 0,
                                0, 0, 0, 0, 0, 0, 0,
                                "", 0, 0, $"Chandelier trail SL {newSl:F2}"
                            );
                        }
                    }
                }
            }
        }

        // Priority 1: Enhanced early invalidation exit
        private bool CheckEarlyInvalidation(Position position, int index)
        {
            try
            {
                if (!EnableEarlyInvalidationExit)
                    return false;

                if (index < 2 || index >= workingBars.Count)
                    return false;

                int entryBarIndex;
                if (!positionOpenBarIndex.TryGetValue(position.Id, out entryBarIndex))
                    return false;

                int barsInTrade = index - entryBarIndex;
                if (barsInTrade > EarlyInvalidationBars)
                    return false; // Only check early bars

                // Get current envelope values
                if (index >= smoothedCore.Length || index >= upperArray.Length || index >= lowerArray.Length)
                    return false;

                double smoothed = smoothedCore[index];
                double upper = upperArray[index];
                double lower = lowerArray[index];
                double close = workingBars.ClosePrices[index];

                double bufferPrice = InvalidationBandBufferPips * Symbol.PipSize;

                bool invalidated = false;
                string reason = "";

                if (position.TradeType == TradeType.Buy)
                {
                    // Buy invalidation: close crosses below midline OR touches lower band (wrong direction)
                    if (close < smoothed - bufferPrice)
                    {
                        invalidated = true;
                        reason = $"EARLY_INVALID: close {close:F5} < midline {smoothed:F5}";
                    }
                    else if (close < lower - bufferPrice)
                    {
                        invalidated = true;
                        reason = $"EARLY_INVALID: close {close:F5} < lower {lower:F5} (wrong direction)";
                    }
                }
                else // Sell
                {
                    // Sell invalidation: close crosses above midline OR touches upper band (wrong direction)
                    if (close > smoothed + bufferPrice)
                    {
                        invalidated = true;
                        reason = $"EARLY_INVALID: close {close:F5} > midline {smoothed:F5}";
                    }
                    else if (close > upper + bufferPrice)
                    {
                        invalidated = true;
                        reason = $"EARLY_INVALID: close {close:F5} > upper {upper:F5} (wrong direction)";
                    }
                }

                if (invalidated)
                {
                    Print($"⚠️ {reason} - PID: {position.Id}");
                    positionExitReason[position.Id] = "EARLY_INVALIDATION";
                    ClosePosition(position);
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                Print($"ERROR in CheckEarlyInvalidation: {ex.Message}");
                return false;
            }
        }

        // Priority 4: Update MAE/MFE metrics for all open positions
        private void UpdatePositionMetrics()
        {
            foreach (var position in Positions)
            {
                if (!IsOurPosition(position))
                    continue;

                if (!entryPrices.ContainsKey(position.Id))
                    continue;

                double entryPrice = entryPrices[position.Id];
                double currentPrice = position.TradeType == TradeType.Buy ? Symbol.Bid : Symbol.Ask;

                // Calculate current P/L in pips
                double pips = (currentPrice - entryPrice) * (position.TradeType == TradeType.Buy ? 1 : -1) / Symbol.PipSize;

                // Track MAE (most negative excursion) and MFE (most positive excursion)
                if (!positionMAE.ContainsKey(position.Id))
                    positionMAE[position.Id] = 0.0;
                if (!positionMFE.ContainsKey(position.Id))
                    positionMFE[position.Id] = 0.0;

                if (pips < positionMAE[position.Id])
                    positionMAE[position.Id] = pips;

                if (pips > positionMFE[position.Id])
                    positionMFE[position.Id] = pips;
            }
        }



        private void CheckFibonacciLevels()
        {
            foreach (var position in Positions.ToList())
            {
                if (!IsOurPosition(position))
                    continue;

                if (StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine && IsRangePosition(position))
                    continue;

                if (!fibPrices.ContainsKey(position.Id) || !fibLevelsHit.ContainsKey(position.Id))
                    continue;

                bool buy = position.TradeType == TradeType.Buy;
                double price = buy ? Symbol.Bid : Symbol.Ask;
                var levels = fibPrices[position.Id];
                int prevHit = fibLevelsHit[position.Id];

                // Check which levels have been hit
                for (int i = prevHit; i < levels.Count; i++)
                {
                    bool levelHit = buy ? price >= levels[i] : price <= levels[i];
                    
                    if (levelHit)
                    {
                        fibLevelsHit[position.Id] = i + 1;
                        
                        // Calculate partial close amount
                        double totalLots = positionLots.ContainsKey(position.Id) ? positionLots[position.Id] : OrderAmount;
                        double partialLots = totalLots / SubOrders;
                        long partialUnits = (long)Symbol.QuantityToVolumeInUnits(partialLots);
                        
                        if (position.VolumeInUnits > Symbol.VolumeInUnitsMin)
                        {
                            var result = ClosePosition(position, partialUnits);
                            if (result.IsSuccessful)
                            {
                                Print($"  ✅ Partial close at Fib{i+1} (Level {levels[i]:F5}) - PID: {position.Id}");
                                
                                // CSV Logging: Log Fib hit (disabled in backtest)
                                if (BacktestLoggingEnabled)
                                {
                                    double partialProfit = (levels[i] - entryPrices[position.Id]) * (buy ? 1 : -1) * partialUnits * Symbol.PipValue / Symbol.PipSize;
                                    LogEvent(position.Id, $"FIBO{i+1}_HIT", levels[i], $"Fibonacci level {i+1} reached", 0.0, 0.0, (long)partialUnits, (long)position.VolumeInUnits, i+1, partialProfit, position.NetProfit);
                                    CaptureScreenshot(position.Id, $"FIBO{i+1}_HIT");
                                    lastScreenshotPrices[position.Id] = levels[i];
                                }
                                
                                UpdateLiveSignal(position);
                            }
                        }
                    }
                    else
                    {
                        break; // Stop checking higher levels
                    }
                }

                // ═══════ SL LADDER: Move SL after Fibonacci hits ═══════
                int hitCount = fibLevelsHit[position.Id];
                if (hitCount > 0 && entryPrices.ContainsKey(position.Id) && originalSL.ContainsKey(position.Id))
                {
                    double entry = entryPrices[position.Id];
                    double baseSL = originalSL[position.Id];
                    double newSL = ComputeLadderSL(entry, levels, baseSL, hitCount);

                    // Only modify if SL needs to move
                    double currentSL = position.StopLoss ?? baseSL;
                    bool shouldMove = buy ? (newSL > currentSL) : (newSL < currentSL);

                    if (shouldMove && Math.Abs(currentSL - newSL) > Symbol.PipSize / 2)
                    {
                        var modifyResult = ModifyPosition(position, newSL, null);
                        if (modifyResult.IsSuccessful)
                        {
                            Print($"  📌 SL moved to {(hitCount == 1 ? "BREAKEVEN" : $"FB{hitCount-1}")} @ {newSL:F5} - PID: {position.Id}");
                            
                            // CSV Logging: Log SL movement (disabled in backtest)
                            if (BacktestLoggingEnabled)
                            {
                                LogEvent(position.Id, "SL_MOVE", price, $"SL moved to level {hitCount}", currentSL, newSL, 0L, (long)position.VolumeInUnits, hitCount, 0.0, position.NetProfit);
                            }
                        }
                        else
                        {
                            Print($"  ⚠️ Failed to move SL: {modifyResult.Error}");
                        }
                    }
                }
            }
        }

        private double ComputeLadderSL(double entry, List<double> fibPrices, double baseSL, int hitCount)
        {
            // SL Ladder Logic:
            // After FB1 hit -> Move SL to entry (breakeven)
            // After FB2 hit -> Move SL to FB1 price
            // After FB3 hit -> Move SL to FB2 price
            // After FB4 hit -> Move SL to FB3 price
            // After FB5 hit -> Move SL to FB4 price

            double newSL = baseSL;

            if (hitCount >= 1)
                newSL = entry;  // Breakeven after FB1

            if (hitCount >= 2 && fibPrices.Count >= 1)
                newSL = fibPrices[0];  // FB1 after FB2 hit

            if (hitCount >= 3 && fibPrices.Count >= 2)
                newSL = fibPrices[1];  // FB2 after FB3 hit

            if (hitCount >= 4 && fibPrices.Count >= 3)
                newSL = fibPrices[2];  // FB3 after FB4 hit

            if (hitCount >= 5 && fibPrices.Count >= 4)
                newSL = fibPrices[3];  // FB4 after FB5 hit

            if (hitCount >= 6 && fibPrices.Count >= 5)
                newSL = fibPrices[4];  // FB5 after FB6 hit

            return Math.Round(newSL, Symbol.Digits);
        }

        private double[] GetFibArray()
        {
            var fibs = new[] { Fib1, Fib2, Fib3, Fib4, Fib5, Fib6 };
            return fibs.Take(SubOrders).Where(x => x > 0).ToArray();
        }

        #endregion

        #region Trade Execution

        /// <summary>
        /// v30: Process a counter-trend entry when RegimeGateMode allows it through.
        /// This wraps ExecuteTrade but marks it as "regime would have blocked" for analysis.
        /// </summary>
        private void ProcessCounterTrendEntry(TradeType tradeType, int index, double entryPrice,
                                              double smoothed, double upperVal, double lowerVal, bool regimeWouldBlock)
        {
            string signalTag = tradeType == TradeType.Buy ? "COUNTER_TREND_BUY" : "COUNTER_TREND_SELL";
            Print($"[v30] {signalTag} allowed through RegimeGateMode={RegimeGateMode} (would be blocked in Filter mode)");
            
            // Pass entry filters (use relaxed v30 filters if enabled)
            string filterReason;
            double envWidthPips, slopePips, spreadPips;
            bool trendConfirmedBuy = tradeType == TradeType.Buy;
            bool trendConfirmedSell = tradeType == TradeType.Sell;
            
            if (!PassesEntryFilters(index, upperVal, lowerVal, trendConfirmedBuy, trendConfirmedSell, out filterReason, out envWidthPips, out slopePips, out spreadPips))
            {
                Print($"[v30] {signalTag} BLOCKED by filter: {filterReason}");
                MarkSignalFilterBlocked(filterReason);
                LogBlocked(signalTag, filterReason, index, smoothed, upperVal, lowerVal);
                return;
            }
            
            Print($"[v30] {signalTag} passed all filters, checking VCE...");
            
            // v29: VCE check - veto high-risk entries
            string vceBlockReason;
            if (ShouldVCEBlockEntry(index, tradeType, smoothed, upperVal, lowerVal, out vceBlockReason))
            {
                Print($"[v30] {signalTag} BLOCKED by VCE: {vceBlockReason}");
                MarkSignalFilterBlocked(vceBlockReason);
                LogBlocked(signalTag, vceBlockReason, index, smoothed, upperVal, lowerVal);
                return;
            }
            
            Print($"[v30] {signalTag} EXECUTING trade!");
            
            // Execute the trade - the v30 logging in ExecuteTrade will record regimeWouldBlock=true
            ExecuteTrade(tradeType, index, entryPrice, smoothed, upperVal, lowerVal, 0);
        }

        private void ExecuteTrade(TradeType tradeType, int index, double entryPrice,
                                  double smoothed, double upperVal, double lowerVal, long traceId = 0)
        {
            Print($"ExecuteTrade() => type={tradeType}, index={index}, entryPrice={entryPrice:F5}");
            
            // v30: Mark signal as executed for tracking
            MarkSignalExecuted();

            // Log entry attempt
            if (traceLogger != null && TraceLevel >= 1 && traceId > 0)
            {
                double atrVal = (atr != null && index < atr.Result.Count) ? atr.Result[index] / Symbol.PipSize : 0;
                double adxVal = (adx != null && index < adx.ADX.Count) ? adx.ADX[index] : 0;
                double envWidthPips = (upperVal - lowerVal) / Symbol.PipSize;
                
                traceLogger.Log(
                    Server.Time, Symbol.Name, workingTimeframe, index, "ENTRY_ATTEMPT", traceId, 0,
                    currentRegime, 0, adxVal, atrVal, envWidthPips, 0, 0, 0, "",
                    tradeType == TradeType.Buy ? "BUY" : "SELL", "", smoothed / Symbol.PipSize, entryPrice / Symbol.PipSize, 0, 0, 0,
                    "", 0, "", 0, 0, 0, 0, 0,
                    0, 0, 0, 0, 0, 0, 0,
                    "", 0, 0, ""
                );
            }

            // Mark this bar as traded to prevent duplicate entries
            lastTradeBarIndex = index;

            
double tradeLots = OrderAmount;

// Note: risk-based sizing is applied after SL distance is computed below

long volumeInUnits;
            // Calculate stop loss
            double slDistance;

// Envelope half-width (used for hybrid SL floor)
double envelopeHalfWidth = Math.Abs(upperVal - lowerVal) / 2.0;

// Base SL from ATR (if available)
double slFromAtr = 0.0;
if (atr != null && atr.Result.Count > 0)
    slFromAtr = atr.Result.LastValue * AtrMultiplier;

if (UseDynamicSL && atr != null)
{
    slDistance = slFromAtr;
}
else
{
    // Fallback: anchor to midline distance
    double distTp1 = Math.Abs(smoothed - entryPrice);
    slDistance = distTp1 * TpSlRatio;
}

// Hybrid SL: never allow a "tiny" stop when the envelope compresses
if (MinStopEnvelopeFactor > 0)
    slDistance = Math.Max(slDistance, envelopeHalfWidth * MinStopEnvelopeFactor);

// Optional hard cap (in pips)
if (MaxStopPips > 0)
    slDistance = Math.Min(slDistance, MaxStopPips * Symbol.PipSize);


// v29: Use improved position sizing if enabled
double stopPips = Math.Max(0.1, slDistance / Symbol.PipSize);
if (V29BaseLotSize > 0.01)
{
    // v29 sizing takes precedence
    tradeLots = CalculateV29PositionSize(stopPips);
}
else if (UseRiskBasedSizing)
{
    // Legacy risk-based sizing
    double riskMoney = Account.Equity * (RiskPercentOfEquity / 100.0);
    double pipValuePerLot = Symbol.PipValue;

    double lots = riskMoney / (stopPips * pipValuePerLot);
    lots = Math.Max(lots, MinLots);
    lots = Math.Min(lots, MaxLots);
    lots = Math.Max(lots, Symbol.VolumeInUnitsMin / Symbol.QuantityToVolumeInUnits(1.0));

    tradeLots = lots;
}
else if (UseRegimeBasedSizing && StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine)
{
    // Legacy regime-based sizing
    double regimeMultiplier = 1.0;
    
    switch (currentRegime)
    {
        case RegimeStateEnum.TrendUp:
        case RegimeStateEnum.TrendDown:
            regimeMultiplier = RiskMultiplierTrend;
            break;
        case RegimeStateEnum.Range:
            regimeMultiplier = RiskMultiplierRange;
            break;
        case RegimeStateEnum.Transition:
            regimeMultiplier = RiskMultiplierTransition;
            break;
        case RegimeStateEnum.HighVol:
            regimeMultiplier = 0.0;
            Print($"⚠️ HighVolatility regime detected at entry - blocking trade");
            return;
    }
    
    tradeLots *= regimeMultiplier;
    tradeLots = Math.Max(tradeLots, MinLots);
    Print($"   Regime-based sizing: {currentRegime} -> multiplier {regimeMultiplier:F2}x -> {tradeLots:F3} lots");
}

volumeInUnits = (long)Symbol.QuantityToVolumeInUnits(tradeLots);

            double slPrice = (tradeType == TradeType.Buy)
                ? (entryPrice - slDistance)
                : (entryPrice + slDistance);

            // Calculate Fibonacci levels
            var fibs = GetFibArray();
            var fibLevelPrices = new List<double>();
            
            foreach (var fib in fibs)
            {
                double fibPrice = (tradeType == TradeType.Buy)
                    ? entryPrice + slDistance * fib
                    : entryPrice - slDistance * fib;
                fibLevelPrices.Add(fibPrice);
            }

            // Execute order
            var result = ExecuteMarketOrder(tradeType, Symbol.Name, volumeInUnits, GetTradeLabelForOrder(tradeType));
            
            if (!result.IsSuccessful)
            {
                Print($"Trade error: {result.Error}");
            }
            else if (result.Position != null)
            {
                var pos = result.Position;
                
                // Set stop loss only (no take profit, we'll manage with partial closes)
                var modify = ModifyPosition(pos, slPrice, null);
                if (!modify.IsSuccessful)
                    Print($"Modify error: {modify.Error}");
                else
                {
                    double slPips = Math.Abs(entryPrice - slPrice) / Symbol.PipSize;
                    Print($"✅ {tradeType} ORDER OPENED - PID: {pos.Id}");

                    // Track entry context (for later analysis)
                    positionOpenBarIndex[pos.Id] = index;
                    if (StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine)
                    {
                        positionEntryRegime[pos.Id] = currentRegime;
                        partial1RDone[pos.Id] = false;
                    }

                    entryEnvWidthPips[pos.Id] = ComputeEnvelopeWidthPips(upperVal, lowerVal);
                    entrySlopePipsPerBar[pos.Id] = ComputeSlopePipsPerBar(index);

                    double atrPips = 0.0;
                    if (atr != null && index < atr.Result.Count)
                        atrPips = atr.Result[index] / Symbol.PipSize;
                    entryAtrPips[pos.Id] = atrPips;

                    double adxVal = 0.0;
                    if (adx != null && index < adx.ADX.Count)
                        adxVal = adx.ADX[index];
                    entryAdx[pos.Id] = adxVal;

                    // Priority 4: Enhanced tracking - setup type, MAE/MFE initialization
                    string setupType = "Unknown";
                    if (StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine)
                    {
                        if (currentRegime == RegimeStateEnum.Range)
                            setupType = "RangeReclaim";
                        else if (currentRegime == RegimeStateEnum.TrendUp || currentRegime == RegimeStateEnum.TrendDown)
                            setupType = "TrendPullback";
                    }
                    positionSetupType[pos.Id] = setupType;
                    positionMAE[pos.Id] = 0.0; // Will be updated on each bar
                    positionMFE[pos.Id] = 0.0;

                    // Map trace to position
                    if (traceId > 0)
                        MapTraceToPosition(traceId, pos.Id);

                    // Log position open
                    if (traceLogger != null && TraceLevel >= 1 && traceId > 0)
                    {
                        double riskPct = GetRiskPctForRegime(currentRegime);
                        double logStopPips = slPips;
                        
                        traceLogger.Log(
                            Server.Time, Symbol.Name, workingTimeframe, index, "OPEN", traceId, pos.Id,
                            currentRegime, 0, adxVal, atrPips, entryEnvWidthPips[pos.Id], 0, entrySlopePipsPerBar[pos.Id], 0, "",
                            tradeType == TradeType.Buy ? "BUY" : "SELL", setupType, smoothed / Symbol.PipSize, entryPrice / Symbol.PipSize, slPrice / Symbol.PipSize, 0, logStopPips,
                            "", tradeLots, "", entryPrice / Symbol.PipSize, slPrice / Symbol.PipSize, 0, riskPct, volumeInUnits,
                            0, 0, 0, 0, 0, 0, 0,
                            "", 0, 0, $"Opened {tradeLots:F2} lots with SL {slPips:F1} pips"
                        );
                    }

                    Print($"   Entry: {entryPrice:F5} | SL: {slPrice:F5} ({slPips:F1} pips) | Volume: {tradeLots:F2} lots");
                    Print($"   Setup: {setupType} | Regime: {currentRegime}");
                    Print($"   Fibonacci Levels: {fibLevelPrices.Count} TPs configured");
                }

                // Store position data
                positionTypes[pos.Id] = tradeType;
                fibLevelsHit[pos.Id] = 0;
                fibPrices[pos.Id] = fibLevelPrices;
                originalSL[pos.Id] = slPrice;
                entryPrices[pos.Id] = entryPrice;
                
                positionLots[pos.Id] = tradeLots;
                
                // v30: Log EVAL row and store evalId mapping for CLOSE row linking
                if (EnableV30CombinedLog)
                {
                    long evalId = NextEvalId();
                    string signalTag = (currentRegime == RegimeStateEnum.Range) 
                        ? (tradeType == TradeType.Buy ? "RANGE_BUY" : "RANGE_SELL")
                        : (tradeType == TradeType.Buy ? "TREND_BUY" : "TREND_SELL");
                    
                    bool regimeWouldBlock = V30CheckRegimeWouldBlock(tradeType);
                    
                    // Run VCE analysis for logging (regardless of VCE mode)
                    VCEAnalysisResult vceResult = null;
                    if (VCEMode != VCEModeEnum.Off || RegimeGateMode == RegimeGateModeEnum.LogPlusVCE)
                    {
                        vceResult = AnalyzeEntryWithVCE(index, tradeType, smoothed, upperVal, lowerVal);
                    }
                    
                    LogV30EvalRow(evalId, index, signalTag, tradeType, regimeWouldBlock, vceResult, entryPrice, slPrice);
                    
                    // Store mapping for CLOSE row
                    _positionToEvalId[pos.Id] = evalId;
                    _positionToSignalTag[pos.Id] = signalTag;
                    
                    Print($"[v30] EVAL logged: EvalId={evalId}, SignalTag={signalTag}, RegimeWouldBlock={regimeWouldBlock}");
                }
                
                // CSV Logging: Initialize and log entry (disabled in backtest)
                if (BacktestLoggingEnabled)
                {
                    InitializeTradeLogging(pos, entryPrice, slPrice, fibLevelPrices);
                    LogTradeEntry(pos, entryPrice, slPrice, fibLevelPrices);
                    LogEvent(pos.Id, "ENTRY", entryPrice, $"Position {(tradeType == TradeType.Buy ? "BUY" : "SELL")} opened", 0.0, 0.0, volumeInUnits, volumeInUnits, 0, 0.0, 0.0);
                    CaptureScreenshot(pos.Id, "ENTRY");
                    lastScreenshotPrices[pos.Id] = entryPrice;
                }
                
                // Draw signal
                if (ShowSignals)
                {
                    DrawLiveSignal(pos);
                }
            }
        }

        private void CleanupPositionData(long positionId)
        {
            positionTypes.Remove(positionId);
            fibLevelsHit.Remove(positionId);
            fibPrices.Remove(positionId);
            originalSL.Remove(positionId);
            entryPrices.Remove(positionId);
            positionLots.Remove(positionId);
            positionOpenBarIndex.Remove(positionId);
            entryEnvWidthPips.Remove(positionId);
            entrySlopePipsPerBar.Remove(positionId);
            entryAtrPips.Remove(positionId);
            entryAdx.Remove(positionId);
            forcedCloseReasons.Remove(positionId);
            // Priority 4: Cleanup enhanced tracking
            positionMAE.Remove(positionId);
            positionMFE.Remove(positionId);
            positionExitReason.Remove(positionId);
            positionSetupType.Remove(positionId);
            // CSV Logging cleanup
            tradeLogFolders.Remove(positionId);
            tradeOpenTimes.Remove(positionId);
            lastScreenshotPrices.Remove(positionId);
            lastSnapshotTimes.Remove(positionId);
            eventCounters.Remove(positionId);
            snapshotCounters.Remove(positionId);
            
            positionEntryRegime.Remove(positionId);
            partial1RDone.Remove(positionId);

            RemoveLiveSignal(positionId);
        }

        #endregion

        #region Position Events

        private void OnPositionClosed(PositionClosedEventArgs e)
        {
            var p = e.Position;
            if (!IsOurPosition(p)) return;


            string eventReason = e.Reason.ToString();
            string closeReason = DetermineCloseReason(p, eventReason);
            double closePrice = p.TradeType == TradeType.Buy ? Symbol.Bid : Symbol.Ask;

            // Priority 4: Capture enhanced exit metrics before cleanup
            double mae = positionMAE.ContainsKey(p.Id) ? positionMAE[p.Id] : 0.0;
            double mfe = positionMFE.ContainsKey(p.Id) ? positionMFE[p.Id] : 0.0;
            string setupType = positionSetupType.ContainsKey(p.Id) ? positionSetupType[p.Id] : "Unknown";
            string exitReason = positionExitReason.ContainsKey(p.Id) ? positionExitReason[p.Id] : closeReason;
            
            double riskR = 0.0;
            double rMultiple = 0.0;
            double pips = 0.0;
            if (entryPrices.ContainsKey(p.Id) && originalSL.ContainsKey(p.Id))
            {
                double entryPrice = entryPrices[p.Id];
                double originalSl = originalSL[p.Id];
                riskR = Math.Abs(entryPrice - originalSl) / Symbol.PipSize;
                pips = (closePrice - entryPrice) * (p.TradeType == TradeType.Buy ? 1 : -1) / Symbol.PipSize;
                if (riskR > 0.1)
                {
                    rMultiple = pips / riskR;
                }
            }
            
            RegimeStateEnum entryRegime = positionEntryRegime.ContainsKey(p.Id) ? positionEntryRegime[p.Id] : RegimeStateEnum.Transition;

            // v30: Log CLOSE row to combined log
            if (EnableV30CombinedLog && _positionToEvalId.ContainsKey(p.Id))
            {
                long evalId = _positionToEvalId[p.Id];
                string signalTag = _positionToSignalTag.ContainsKey(p.Id) ? _positionToSignalTag[p.Id] : "";
                
                // Determine ActualResult
                string actualResult;
                if (p.NetProfit > 0)
                    actualResult = "WIN";
                else if (Math.Abs(pips) < 5) // Less than 5 pips = essentially breakeven
                    actualResult = "BE";
                else
                    actualResult = "LOSS";
                
                int barsHeld = positionOpenBarIndex.ContainsKey(p.Id) 
                    ? workingBars.Count - 1 - positionOpenBarIndex[p.Id] 
                    : 0;
                
                LogV30CloseRow(p.Id, evalId, signalTag, p.TradeType, actualResult,
                              p.NetProfit, pips, exitReason, barsHeld, mfe, mae);
                
                // Cleanup v30 mappings
                _positionToEvalId.Remove(p.Id);
                if (_positionToSignalTag.ContainsKey(p.Id))
                    _positionToSignalTag.Remove(p.Id);
            }

            // CSV Logging: Log final close (disabled in backtest)
            if (BacktestLoggingEnabled && tradeLogFolders.ContainsKey(p.Id))
            {
                LogTradeClose(p, closeReason, closePrice);
                LogEvent(p.Id, "CLOSE", closePrice, $"Position closed: {closeReason}", 0.0, 0.0, 0L, 0L, 0, p.GrossProfit, p.NetProfit);
                CaptureScreenshot(p.Id, "CLOSE");
            }

            // Trace logging: EXIT
            if (traceLogger != null && TraceLevel >= 1)
            {
                long traceId = GetTraceId(p.Id);
                if (traceId > 0)
                {
                    int barsInTrade = 0;
                    if (positionOpenBarIndex.ContainsKey(p.Id))
                        barsInTrade = workingBars.Count - 1 - positionOpenBarIndex[p.Id];
                    
                    double maeR = (riskR > 0.1 && mae > 0) ? mae / riskR : 0;
                    double mfeR = (riskR > 0.1 && mfe > 0) ? mfe / riskR : 0;
                    
                    traceLogger.Log(
                        Server.Time, Symbol.Name, workingTimeframe, workingBars.Count - 1, "EXIT", traceId, p.Id,
                        entryRegime, 0, 0, 0, 0, 0, 0, 0, "",
                        p.TradeType == TradeType.Buy ? "BUY" : "SELL", setupType, 0, 0, 0, 0, 0,
                        exitReason, 0, "", closePrice / Symbol.PipSize, 0, 0, 0, 0,
                        p.NetProfit, pips, rMultiple, mae, mfe, maeR, mfeR,
                        "", barsInTrade, 0, $"{exitReason} profit={p.NetProfit:F2} pips={pips:F1}"
                    );
                }
            }

            CleanupPositionData(p.Id);
            
            
            // Update stop-loss cooldown / pause logic
            bool isStopLoss = !string.IsNullOrEmpty(eventReason) && eventReason.IndexOf("Stop", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isStopLoss)
            {
                lastStopLossBarIndex = workingBars.Count - 1;
                consecutiveStopLosses++;

                if (MaxConsecutiveStopLosses > 0 && StopLossPauseBars > 0 && consecutiveStopLosses >= MaxConsecutiveStopLosses)
                {
                    pauseTradingUntilBarIndex = lastStopLossBarIndex + StopLossPauseBars;
                    Print($"[RISK] Stop-loss streak={consecutiveStopLosses}. Pausing entries for {StopLossPauseBars} bars.");
                }
            }
            else
            {
                // Reset streak on non-SL closes (especially profitable ones)
                if (p.NetProfit > 0)
                    consecutiveStopLosses = 0;
            }

            Print($"🔴 POSITION CLOSED - PID: {p.Id}");
            Print($"   Reason: {exitReason} | Profit: ${p.NetProfit:F2} ({pips:F1} pips)");
            Print($"   Setup: {setupType} | Regime: {entryRegime} | R-Multiple: {rMultiple:F2}R");
            Print($"   MAE: {mae:F1} pips | MFE: {mfe:F1} pips | Risk: {riskR:F1} pips");
        }

        #endregion

        #region Nadaraya Watson Calculations

        private double ComputeNadarayaWatson(int index, Bars bars)
        {
            double sumW = 0.0;
            double sumP = 0.0;
            
            for (int i = Math.Max(0, index - Bandwidth); i <= index; i++)
            {
                double w = Gauss(index - i);
                sumW += w;
                sumP += bars.ClosePrices[i] * w;
            }
            
            return sumP / sumW;
        }

        private double ComputeMeanAbsError(int index, double mean, Bars bars)
        {
            double sumAbs = 0.0;
            double sumW = 0.0;
            
            for (int i = Math.Max(0, index - Bandwidth); i <= index; i++)
            {
                double w = Gauss(index - i);
                sumW += w;
                sumAbs += Math.Abs(bars.ClosePrices[i] - mean) * w;
            }
            
            return sumAbs / sumW;
        }

        private double Gauss(int x)
        {
            if (Bandwidth <= 0)
                return 0.0;
            return Math.Exp(-(x * x) / (2.0 * Bandwidth * Bandwidth));
        }

        private bool IsSlopeUp(int index)
        {
            for (int i = index - SlopeConfirmBars + 1; i <= index; i++)
            {
                if (i <= 0)
                    continue;
                    
                double curr = smoothedCore[i];
                double prev = smoothedCore[i - 1];
                
                if (double.IsNaN(curr) || double.IsNaN(prev))
                    return false;
                    
                if (curr < prev)
                    return false;
            }
            return true;
        }

        private bool IsSlopeDown(int index)
        {
            for (int i = index - SlopeConfirmBars + 1; i <= index; i++)
            {
                if (i <= 0)
                    continue;
                    
                double curr = smoothedCore[i];
                double prev = smoothedCore[i - 1];
                
                if (double.IsNaN(curr) || double.IsNaN(prev))
                    return false;
                    
                if (curr > prev)
                    return false;
            }
            return true;
        }

        private bool IsSlopeUpMTF(int index, double[] smoothArray)
        {
            if (index < 2 || smoothArray.Length < index + 1)
                return false;

            double curr = smoothArray[index];
            double prev = smoothArray[index - 1];

            return !double.IsNaN(curr) && !double.IsNaN(prev) && curr > prev;
        }

        private bool IsSlopeDownMTF(int index, double[] smoothArray)
        {
            if (index < 2 || smoothArray.Length < index + 1)
                return false;

            double curr = smoothArray[index];
            double prev = smoothArray[index - 1];

            return !double.IsNaN(curr) && !double.IsNaN(prev) && curr < prev;
        }

        #endregion

        #region Multi-Timeframe

        private void UpdateMultiTimeframeData()
        {
            if (htfBars != null)
            {
                int htfIndex = htfBars.Count - 1;
                if (htfIndex >= 0 && htfSmoothed.Length <= htfIndex)
                {
                    Array.Resize(ref htfSmoothed, htfIndex + 1);
                }
            }
        }

        private void SetupHigherTimeframe()
        {
            if (HTFMode == HTFModeEnum.Auto)
            {
                htfTimeFrame = GetAutoHTF(workingTimeframe);
            }
            else
            {
                TimeFrame manual = ParseTimeFrame(ManualHTF);
                htfTimeFrame = manual ?? TimeFrame.Hour4;
            }

            htfBars = MarketData.GetBars(htfTimeFrame);
            htfSmoothed = new double[htfBars.Count];
            
            Print($"HTF Setup: Working TF = {workingTimeframe}, HTF = {htfTimeFrame}");
        }

        private TimeFrame GetAutoHTF(TimeFrame currentTF)
        {
            // M1 → M15
            if (currentTF == TimeFrame.Minute)
                return TimeFrame.Minute15;
            
            // M5 → M15
            if (currentTF == TimeFrame.Minute5)
                return TimeFrame.Minute15;
            
            // M15 → H1
            if (currentTF == TimeFrame.Minute15)
                return TimeFrame.Hour;
            
            // M30 → H1
            if (currentTF == TimeFrame.Minute30)
                return TimeFrame.Hour;
            
            // H1 → H4
            if (currentTF == TimeFrame.Hour)
                return TimeFrame.Hour4;
            
            // H4 → D1
            if (currentTF == TimeFrame.Hour4)
                return TimeFrame.Daily;
            
            // D1 → W1
            if (currentTF == TimeFrame.Daily)
                return TimeFrame.Weekly;
            
            // W1 → MN1
            if (currentTF == TimeFrame.Weekly)
                return TimeFrame.Monthly;
            
            // Default: use H4
            return TimeFrame.Hour4;
        }

        private void InitializeHTFHistoricalData()
        {
            if (htfBars == null || htfBars.Count < 3)
            {
                Print("[HTF INIT] Not enough HTF bars to initialize");
                return;
            }

            // Calculate smoothed values for recent HTF bars
            int barsToCalculate = Math.Min(50, htfBars.Count);
            Print($"[HTF INIT] Calculating smoothed values for last {barsToCalculate} HTF bars...");

            for (int i = htfBars.Count - barsToCalculate; i < htfBars.Count; i++)
            {
                if (i < Bandwidth)
                    continue;

                double htfSmooth = ComputeNadarayaWatson(i, htfBars);
                
                if (htfSmoothed.Length <= i)
                    Array.Resize(ref htfSmoothed, i + 1);
                    
                htfSmoothed[i] = htfSmooth;
            }

            Print($"[HTF INIT] Initialized {barsToCalculate} HTF bars. Current HTF trend: " +
                  $"Up={IsSlopeUpMTF(htfBars.Count - 1, htfSmoothed)}, Down={IsSlopeDownMTF(htfBars.Count - 1, htfSmoothed)}");
        }

        #endregion

        #region Drawing on Chart

        private void DrawIndicators(int index, double smoothed, double upperVal, double lowerVal,
                                    bool trendUp, bool trendDown)
        {
            // Skip drawing in backtesting mode (Chart API not available)
            if (IsBacktesting) return;

            DateTime time = workingBars.OpenTimes[index];

            // Determine smooth line color based on trend
            Color smoothColor = trendUp ? upColor : (trendDown ? downColor : neutralColor);

            // Draw Nadaraya Smooth Line
            if (index > 0)
            {
                DateTime prevTime = workingBars.OpenTimes[index - 1];
                double prevSmoothed = smoothedCore[index - 1];

                if (!double.IsNaN(prevSmoothed) && !double.IsNaN(smoothed))
                {
                    Chart.DrawTrendLine($"Smooth_{index}", prevTime, prevSmoothed, time, smoothed,
                        smoothColor, 2, LineStyle.Solid);
                }
            }

            // Draw Upper Envelope
            if (index > 0)
            {
                DateTime prevTime = workingBars.OpenTimes[index - 1];
                double prevUpper = upperArray[index - 1];

                if (!double.IsNaN(prevUpper) && !double.IsNaN(upperVal))
                {
                    Chart.DrawTrendLine($"Upper_{index}", prevTime, prevUpper, time, upperVal,
                        envelopeUpperColor, 1, LineStyle.Dots);
                }
            }

            // Draw Lower Envelope
            if (index > 0)
            {
                DateTime prevTime = workingBars.OpenTimes[index - 1];
                double prevLower = lowerArray[index - 1];

                if (!double.IsNaN(prevLower) && !double.IsNaN(lowerVal))
                {
                    Chart.DrawTrendLine($"Lower_{index}", prevTime, prevLower, time, lowerVal,
                        envelopeLowerColor, 1, LineStyle.Dots);
                }
            }

            // Draw EMA
            if (index > 0 && emaArray.Length > index)
            {
                DateTime prevTime = workingBars.OpenTimes[index - 1];
                double prevEma = emaArray[index - 1];
                double currEma = emaArray[index];

                if (!double.IsNaN(prevEma) && !double.IsNaN(currEma))
                {
                    Chart.DrawTrendLine($"EMA_{index}", prevTime, prevEma, time, currEma,
                        emaColor, 1, LineStyle.Solid);
                }
            }
        }

        private void DrawLiveSignal(Position p)
        {
            // Skip drawing in backtesting mode (Chart API not available)
            if (IsBacktesting) return;

            if (!entryPrices.ContainsKey(p.Id) || !originalSL.ContainsKey(p.Id) || !fibPrices.ContainsKey(p.Id))
            {
                Print($"[VISUAL] Cannot draw live signal for PID={p.Id} - missing data");
                return;
            }

            string tag = $"LIVE_{p.Id}";
            bool buy = p.TradeType == TradeType.Buy;
            double entry = entryPrices[p.Id];
            double sl = p.StopLoss ?? originalSL[p.Id];
            var levels = fibPrices[p.Id];

            DateTime signalTime = Server.Time;

            // Draw entry arrow
            Chart.DrawIcon($"{tag}_ENTRY", 
                buy ? ChartIconType.UpTriangle : ChartIconType.DownTriangle,
                signalTime, entry,
                buy ? upColor : downColor);

            // Draw SL line and label (short dash)
            DateTime lineEnd = signalTime.AddMinutes(0.5);
            Chart.DrawTrendLine($"{tag}_SL", signalTime, sl, lineEnd, sl, slColor, 2, LineStyle.Solid);
            Chart.DrawText($"{tag}_SL_TXT", $"SL ({Math.Abs(entry - sl) / Symbol.PipSize:F1}p)", 
                signalTime, sl, slColor);

            // Draw Fibonacci levels
            for (int i = 0; i < levels.Count; i++)
            {
                Chart.DrawTrendLine($"{tag}_FIB{i+1}", signalTime, levels[i], lineEnd, levels[i], fibColor, 1, LineStyle.DotsRare);
                
                double totalLots = positionLots.ContainsKey(p.Id) ? positionLots[p.Id] : OrderAmount;
            double partialLots = totalLots / SubOrders;
                double pips = Math.Abs(levels[i] - entry) / Symbol.PipSize;
                
                Chart.DrawText($"{tag}_FIB{i+1}_TXT", 
                    $"FB{i+1} ({pips:F1}p) ({partialLots:F2})",
                    signalTime, levels[i], fibColor);
            }
        }

        private void UpdateLiveSignal(Position p)
        {
            RemoveLiveSignal(p.Id);
            DrawLiveSignal(p);
        }

        private void RemoveLiveSignal(long positionId)
        {
            // Skip in backtesting mode (Chart API not available)
            if (IsBacktesting) return;

            string tag = $"LIVE_{positionId}";
            
            Chart.RemoveObject($"{tag}_ENTRY");
            Chart.RemoveObject($"{tag}_SL");
            Chart.RemoveObject($"{tag}_SL_TXT");
            
            for (int i = 1; i <= 10; i++)
            {
                Chart.RemoveObject($"{tag}_FIB{i}");
                Chart.RemoveObject($"{tag}_FIB{i}_TXT");
            }
        }

        #endregion

        #region Historical Signals

        private void CalculateHistoricalSignals()
        {
            Print("Calculating historical signals...");

            // If HistoricalBars = 0, scan ALL bars; otherwise scan the specified number
            int startIndex = HistoricalBars == 0 ? 0 : Math.Max(0, workingBars.Count - HistoricalBars);
            int signalCount = 0;
            
            for (int i = startIndex; i < workingBars.Count; i++)
            {
                if (i >= smoothedCore.Length)
                {
                    ResizeArraysIfNeeded(i);
                }

                if (i < Math.Max(Bandwidth, EmaPeriod))
                    continue;

                // Calculate indicators
                double smoothed = ComputeNadarayaWatson(i, workingBars);
                smoothedCore[i] = smoothed;

                double mae = ComputeMeanAbsError(i, smoothed, workingBars);
                double upperVal = smoothed + mae * Multiplier;
                double lowerVal = smoothed - mae * Multiplier;

                upperArray[i] = upperVal;
                lowerArray[i] = lowerVal;
                emaArray[i] = ema.Result[i];

                // Draw indicators
                if (ShowIndicators && i > 0)
                {
                    bool slopeUp = IsSlopeUp(i);
                    bool slopeDown = IsSlopeDown(i);
                    DrawIndicators(i, smoothed, upperVal, lowerVal, slopeUp, slopeDown);
                }

                // Check for signals
                if (i >= 2)
                {
                    bool slopeUp = IsSlopeUp(i);
                    bool slopeDown = IsSlopeDown(i);

                    double barLow = workingBars.LowPrices[i];
                    double barHigh = workingBars.HighPrices[i];

                    double currentEma = emaArray[i];
                    double prevEma = emaArray[i - 1];
                    double prevSmoothed = smoothedCore[i - 1];

                    bool emaCrossedAbove = prevEma <= prevSmoothed && currentEma > smoothed;
                    bool emaCrossedBelow = prevEma >= prevSmoothed && currentEma < smoothed;

                    if (emaCrossedAbove && barLow <= lowerVal && slopeUp)
                    {
                        DrawHistoricalSignal(i, TradeType.Buy, lowerVal, smoothed);
                        signalCount++;
                    }
                    else if (emaCrossedBelow && barHigh >= upperVal && slopeDown)
                    {
                        DrawHistoricalSignal(i, TradeType.Sell, upperVal, smoothed);
                        signalCount++;
                    }
                }
            }

            Print($"Found {signalCount} historical signals");
        }

        private void DrawHistoricalSignal(int index, TradeType type, double entry, double smoothed)
        {
            if (!ShowSignals)
                return;

            bool buy = type == TradeType.Buy;
            DateTime time = workingBars.OpenTimes[index];

            // Calculate SL
            double slDistance;
            if (UseDynamicSL && atr != null && index < atr.Result.Count)
            {
                slDistance = atr.Result[index] * AtrMultiplier;
            }
            else
            {
                double distTp1 = Math.Abs(smoothed - entry);
                slDistance = distTp1 * TpSlRatio;
            }

            double sl = buy ? entry - slDistance : entry + slDistance;

            // Calculate Fibonacci levels
            var fibs = GetFibArray();
            var levels = new List<double>();
            
            foreach (var fib in fibs)
            {
                double fibPrice = buy ? entry + slDistance * fib : entry - slDistance * fib;
                levels.Add(fibPrice);
            }

            string tag = $"HIST_{index}_{time.Ticks}";

            // Draw entry arrow (skip in backtesting - Chart API not available)
            if (!IsBacktesting)
            {
                Chart.DrawIcon($"{tag}_ENTRY",
                    buy ? ChartIconType.UpTriangle : ChartIconType.DownTriangle,
                    time, entry,
                    buy ? upColor : downColor);

                // Draw SL line and text (short dash)
                DateTime lineEnd = time.AddMinutes(0.5);
                Chart.DrawTrendLine($"{tag}_SL_LINE", time, sl, lineEnd, sl, slColor, 2, LineStyle.Solid);
                Chart.DrawText($"{tag}_SL_TXT", 
                    $"SL ({Math.Abs(entry - sl) / Symbol.PipSize:F1}p)", 
                    time, sl, slColor);

                // Draw Fibonacci levels with pip and dollar info
                double partialLots = OrderAmount / SubOrders;
                for (int k = 0; k < levels.Count; k++)
                {
                    double pips = Math.Abs(levels[k] - entry) / Symbol.PipSize;
                    double dollars = pips * Symbol.PipValue * partialLots;
                    
                    Chart.DrawTrendLine($"{tag}_FB{k+1}_LINE", time, levels[k], lineEnd, levels[k], fibColor, 1, LineStyle.DotsRare);
                    Chart.DrawText($"{tag}_FB{k+1}_TXT",
                        $"FB{k+1} ({pips:F1}p) {dollars:F2}$ ({partialLots:F2})",
                        time, levels[k],
                        fibColor);
                }
            }

            // Simulate outcome
            SimulateHistoricalTrade(index, type, entry, sl, levels, tag);
        }

        private void SimulateHistoricalTrade(int startIndex, TradeType type, double entry, double sl, 
                                              List<double> levels, string tag)
        {
            bool buy = type == TradeType.Buy;
            double partialLots = OrderAmount / SubOrders;
            double remainingLots = OrderAmount;
            int levelsHit = 0;
            double totalProfit = 0;
            double totalPips = 0;

            // Walk forward bars
            for (int bar = startIndex + 1; bar < workingBars.Count; bar++)
            {
                double high = workingBars.HighPrices[bar];
                double low = workingBars.LowPrices[bar];

                // Check SL first
                bool slHit = buy ? low <= sl : high >= sl;
                if (slHit)
                {
                    double pips = (sl - entry) * (buy ? -1 : 1) / Symbol.PipSize;
                    double dollars = pips * Symbol.PipValue * remainingLots;
                    totalProfit += dollars;
                    totalPips += pips * remainingLots;
                    break;
                }

                // Check Fib levels
                while (levelsHit < levels.Count)
                {
                    bool levelHit = buy ? high >= levels[levelsHit] : low <= levels[levelsHit];
                    
                    if (levelHit)
                    {
                        double pips = (levels[levelsHit] - entry) * (buy ? 1 : -1) / Symbol.PipSize;
                        double dollars = pips * Symbol.PipValue * partialLots;
                        totalProfit += dollars;
                        totalPips += pips * partialLots;
                        remainingLots -= partialLots;
                        levelsHit++;
                    }
                    else
                    {
                        break;
                    }
                }

                // If all levels hit, exit
                if (levelsHit >= levels.Count)
                    break;
            }

            // Draw summary (optional - can be removed for cleaner chart)
            if (!IsBacktesting)
            {
                Color summaryColor = totalProfit >= 0 ? Color.LimeGreen : Color.Red;
                Chart.DrawText($"{tag}_SUMMARY",
                    $"{totalProfit:F2}$ ({totalPips / OrderAmount:F1}p) [FB{levelsHit}/{levels.Count}]",
                    workingBars.OpenTimes[startIndex],
                    entry + (buy ? Symbol.PipSize * 15 : -Symbol.PipSize * 15),
                    summaryColor);
            }
        }

        #endregion

        
#region Decision Logging & Entry Filters

private bool BacktestLoggingEnabled => EnableCSVLog && (!IsBacktesting || EnableBacktestLogging);

private void EnsureRunLogFolder()
{
    try
    {
        if (!Directory.Exists(LogFolder))
            Directory.CreateDirectory(LogFolder);

        // In backtests, multiple runs can share the same historical Server.Time.
        // Use wall-clock UTC to prevent collisions.
        if (IsBacktesting)
        {
            string tag = string.IsNullOrWhiteSpace(RunTag) ? "" : $"_{RunTag.Trim()}";
            string folderName = $"BACKTEST_{Symbol.Name}_{workingTimeframe}{tag}_{runStartWallClockUtc:yyyyMMdd_HHmmss}";
            string full = Path.Combine(LogFolder, folderName);

            if (!Directory.Exists(full))
                Directory.CreateDirectory(full);

            // Redirect all logs into the run folder
            LogFolder = full;
        }
    }
    catch (Exception ex)
    {
        Print($"[LOG ERROR] EnsureRunLogFolder: {ex.Message}");
    }
}

    // --- v24 fix: spread conversion is PRICE->PIPS via PipSize (Spotware forum)
    private double GetSpreadPips()
    {
        // Symbol.Spread is a price difference (Ask-Bid). Convert to pips using PipSize.
        return Symbol.PipSize <= 0 ? 0 : (Symbol.Spread / Symbol.PipSize);
    }


private void InitializeDecisionLog()
{
    try
    {
        if (!EnableDecisionLog) return;

        EnsureRunLogFolder();

        string stamp = runStartWallClockUtc.ToString("yyyyMMdd_HHmmss");
        string tfName = workingTimeframe.ToString().Replace(" ", "");
        decisionLogCsvPath = Path.Combine(LogFolder, $"decision_log_{Symbol.Name}_{tfName}_{stamp}.csv");

        if (!File.Exists(decisionLogCsvPath))
        {
            string header =
                "Time,BarIndex,Bid,Ask,SpreadPips,Smoothed,Upper,Lower,EnvWidthPips," +
                "SlopePipsPerBar,SlopeUp,SlopeDown,HTFUp,HTFDown,TrendBuy,TrendSell," +
                "RecentBuyCross,RecentSellCross,BarHigh,BarLow,BarClose,TouchUpper,TouchLower," +
                "ReclaimBuy,ReclaimSell,Positions,Signal,BlockReason," +
                "AtrPips,AtrSma,AtrSpikeRatio,Adx,PauseUntilBar,LastStopLossBar";

            File.WriteAllText(decisionLogCsvPath, header);
        }

        decisionLogWriter = new StreamWriter(decisionLogCsvPath, append: true, Encoding.UTF8, bufferSize: 64 * 1024)
        {
            AutoFlush = false
        };

        Print($"[DECISION LOG] Initialized: {decisionLogCsvPath}");
    }
    catch (Exception ex)
    {
        Print($"[DECISION LOG ERROR] Init failed: {ex.Message}");
    }
}

private void FlushDecisionLog()
{
    try
    {
        lock (decisionLogLock)
        {
            decisionLogWriter?.Flush();
        }
    }
    catch { }
}

private void CloseDecisionLog()
{
    try
    {
        lock (decisionLogLock)
        {
            decisionLogWriter?.Flush();
            decisionLogWriter?.Dispose();
            decisionLogWriter = null;
        }
    }
    catch { }
}

private double ComputeEnvelopeWidthPips(double upperVal, double lowerVal)
{
    return Math.Abs(upperVal - lowerVal) / Symbol.PipSize;
}

private double ComputeSlopePipsPerBar(int index)
{
    int lb = Math.Max(1, SlopeStrengthLookback);
    if (index - lb < 0) return 0.0;

    double a = smoothedCore[index];
    double b = smoothedCore[index - lb];
    if (double.IsNaN(a) || double.IsNaN(b)) return 0.0;

    return Math.Abs(a - b) / (lb * Symbol.PipSize);
}


private int GetMacroTrendSign(int index, out double macroSlopeAtrPerBar)
{
    macroSlopeAtrPerBar = 0.0;
    if (!EnableMacroTrendFilter) return 0;

    int lb = Math.Max(2, MacroSlopeLookbackBars);
    if (index - lb < 0) return 0;

    double a = smoothedCore[index];
    double b = smoothedCore[index - lb];
    if (double.IsNaN(a) || double.IsNaN(b)) return 0;

    double delta = a - b; // signed

    if (atr == null || index >= atr.Result.Count || atr.Result[index] <= 0)
    {
        // Fallback: if no ATR available, only use sign when threshold is zero.
        if (MacroMinSlopeAtrRatioPerBar <= 0)
            return delta > 0 ? 1 : (delta < 0 ? -1 : 0);
        return 0;
    }

    // Normalize to ATR per bar
    macroSlopeAtrPerBar = Math.Abs(delta) / (lb * atr.Result[index]);

    if (MacroMinSlopeAtrRatioPerBar > 0 && macroSlopeAtrPerBar < MacroMinSlopeAtrRatioPerBar)
        return 0;

    return delta > 0 ? 1 : (delta < 0 ? -1 : 0);
}

private bool PassesEntryFilters(int index, double upperVal, double lowerVal, bool trendBuy, bool trendSell, out string reason,
                                out double envWidthPips, out double slopePipsPerBar, out double spreadPips)
{
    reason = "";
    envWidthPips = ComputeEnvelopeWidthPips(upperVal, lowerVal);
    slopePipsPerBar = ComputeSlopePipsPerBar(index);

    // Spread in pips (convert price spread to pips)
    spreadPips = GetSpreadPips();

    if (!EnableEntryFilters)
        return true;

    // Global pause after a stop-loss cluster (set in OnPositionClosed)
    if (pauseTradingUntilBarIndex != int.MinValue && index <= pauseTradingUntilBarIndex)
    {
        reason = $"PAUSE_UNTIL({pauseTradingUntilBarIndex})";
        return false;
    }

    // Cooldown after *any* trade
    if (CooldownBars > 0 && lastTradeBarIndex >= 0 && index - lastTradeBarIndex < CooldownBars)
    {
        reason = $"COOLDOWN({CooldownBars})";
        return false;
    }

    // Cooldown specifically after a Stop Loss
    if (CooldownAfterStopLossBars > 0 && lastStopLossBarIndex != int.MinValue && index - lastStopLossBarIndex < CooldownAfterStopLossBars)
    {
        reason = $"COOLDOWN_AFTER_SL({CooldownAfterStopLossBars})";
        return false;
    }

    if (MaxSpreadPips > 0 && spreadPips > MaxSpreadPips)
    {
        reason = $"SPREAD>{MaxSpreadPips:F1}";
        return false;
    }

    if (MinEnvelopeWidthPips > 0 && envWidthPips < MinEnvelopeWidthPips)
    {
        reason = $"ENV<{MinEnvelopeWidthPips:F0}";
        return false;
    }

    // Volatility-aware filters (requires ATR)
    double atrPips = 0.0;
    if (atr != null && index < atr.Result.Count)
        atrPips = atr.Result[index] / Symbol.PipSize;

    if (atrPips > 0.0)
    {
        // Envelope width should be meaningful relative to ATR (avoid ultra-tight chop & avoid extreme spikes)
        if (MinEnvWidthAtrRatio > 0 && envWidthPips < atrPips * MinEnvWidthAtrRatio)
        {
            reason = $"ENV/ATR<{MinEnvWidthAtrRatio:F2}";
            return false;
        }

        if (MaxEnvWidthAtrRatio > 0 && envWidthPips > atrPips * MaxEnvWidthAtrRatio)
        {
            reason = $"ENV/ATR>{MaxEnvWidthAtrRatio:F2}";
            return false;
        }

        // Slope strength normalized to ATR
        if (MinSlopeAtrRatioPerBar > 0 && slopePipsPerBar < atrPips * MinSlopeAtrRatioPerBar)
        {
            reason = $"SLOPE/ATR<{MinSlopeAtrRatioPerBar:F2}";
            return false;
        }

        // ATR spike (avoid news-like volatility)
        if (atrSma != null && index < atrSma.Result.Count && atrSma.Result[index] > 0)
        {
            double spikeRatio = atr.Result[index] / atrSma.Result[index];
            if (MaxAtrSpikeRatio > 0 && spikeRatio > MaxAtrSpikeRatio)
            {
                reason = $"ATR_SPIKE>{MaxAtrSpikeRatio:F2}";
                return false;
            }
        }
    }

    // Absolute slope filter (in pips/bar)
    if (MinSlopePipsPerBar > 0 && slopePipsPerBar < MinSlopePipsPerBar)
    {
        reason = $"SLOPE<{MinSlopePipsPerBar:F2}";
        return false;
    }

    // ADX chop filter (optional)
    if (EnableAdxFilter && adx != null && index < adx.ADX.Count && MinAdx > 0)
    {
        double adxVal = adx.ADX[index];
        if (adxVal < MinAdx)
        {
            reason = $"ADX<{MinAdx:F0}";
            return false;
        }
    }



// Macro trend regime gate (optional): prevents the bot from fighting a strong higher-order drift.
// Example: in strong macro-up regimes, skip shorts unless explicitly allowed.
if (EnableMacroTrendFilter)
{
    int macroSign = GetMacroTrendSign(index, out double macroSlopeAtr);
    if (macroSign > 0 && trendSell)
    {
        if (!AllowCounterTrendTrades)
        {
            reason = "MACRO_UP";
            return false;
        }

        // If counter-trend is allowed, demand stronger trend strength (ADX) to avoid death-by-chop shorts.
        if (EnableAdxFilter && adx != null && index < adx.ADX.Count && CounterTrendMinAdx > 0)
        {
            double adxVal = adx.ADX[index];
            if (adxVal < CounterTrendMinAdx)
            {
                reason = $"MACRO_UP+ADX<{CounterTrendMinAdx:F0}";
                return false;
            }
        }
    }
    else if (macroSign < 0 && trendBuy)
    {
        if (!AllowCounterTrendTrades)
        {
            reason = "MACRO_DOWN";
            return false;
        }

        if (EnableAdxFilter && adx != null && index < adx.ADX.Count && CounterTrendMinAdx > 0)
        {
            double adxVal = adx.ADX[index];
            if (adxVal < CounterTrendMinAdx)
            {
                reason = $"MACRO_DOWN+ADX<{CounterTrendMinAdx:F0}";
                return false;
            }
        }
    }
}

    // Must have a directional bias.
    if (!trendBuy && !trendSell)
    {
        reason = "NO_TREND";
        return false;
    }

    // ========== v26 ENTRY CONFIRMATION FILTERS ==========
    if (EnableV26EntryConfirmation)
    {
        // FILTER 1: RSI Exhaustion Filter
        // Block buys when RSI > overbought (momentum exhausted)
        // Block sells when RSI < oversold (momentum exhausted)
        if (rsi != null && index < rsi.Result.Count)
        {
            double rsiVal = rsi.Result[index];
            if (trendBuy && rsiVal > RsiOverbought)
            {
                reason = $"RSI>{RsiOverbought}";
                return false;
            }
            if (trendSell && rsiVal < RsiOversold)
            {
                reason = $"RSI<{RsiOversold}";
                return false;
            }
        }

        // FILTER 2: Candle Direction Confirmation
        // Buy only on bullish candle (close > open)
        // Sell only on bearish candle (close < open)
        if (RequireCandleDirection && index < workingBars.Count)
        {
            double close = workingBars.ClosePrices[index];
            double open = workingBars.OpenPrices[index];
            
            if (trendBuy && close < open)
            {
                reason = "CANDLE_BEARISH";
                return false;
            }
            if (trendSell && close > open)
            {
                reason = "CANDLE_BULLISH";
                return false;
            }
        }

        // FILTER 3: Bar Close Near Envelope Confirmation
        // Ensure close is near the envelope edge (not just a wick touch)
        if (CloseNearEnvelopePct > 0 && index < workingBars.Count)
        {
            double close = workingBars.ClosePrices[index];
            double v26Upper = index < upperArray.Length ? upperArray[index] : double.NaN;
            double v26Lower = index < lowerArray.Length ? lowerArray[index] : double.NaN;
            
            if (!double.IsNaN(v26Upper) && !double.IsNaN(v26Lower))
            {
                double envWidth = v26Upper - v26Lower;
                double threshold = envWidth * CloseNearEnvelopePct / 100.0;
                
                if (trendBuy)
                {
                    // For buys, close should be near lower envelope
                    double distanceFromLower = close - v26Lower;
                    if (distanceFromLower > threshold)
                    {
                        reason = $"CLOSE_FAR_FROM_LOWER";
                        return false;
                    }
                }
                if (trendSell)
                {
                    // For sells, close should be near upper envelope
                    double distanceFromUpper = v26Upper - close;
                    if (distanceFromUpper > threshold)
                    {
                        reason = $"CLOSE_FAR_FROM_UPPER";
                        return false;
                    }
                }
            }
        }
    }

    return true;
}


private bool IsReclaimBuy(int index, double lowerVal)
{
    if (!RequireReclaimConfirmation) return true;

    double buffer = ReclaimCloseBufferPips * Symbol.PipSize;

    bool ReclaimOk(int i)
    {
        if (i < 0 || i >= workingBars.Count) return false;
        double close = workingBars.ClosePrices[i];
        double open = workingBars.OpenPrices[i];
        if (RequireReclaimCandleDirection && close <= open) return false;
        double band = (i < lowerArray.Length) ? lowerArray[i] : lowerVal;
        return workingBars.LowPrices[i] <= band && close >= (band + buffer);
    }

    bool Breach(int i)
    {
        if (i < 0 || i >= workingBars.Count) return false;
        double band = (i < lowerArray.Length) ? lowerArray[i] : lowerVal;
        return workingBars.LowPrices[i] <= band;
    }

    bool Reclaim(int i)
    {
        if (i < 0 || i >= workingBars.Count) return false;
        double close = workingBars.ClosePrices[i];
        double open = workingBars.OpenPrices[i];
        if (RequireReclaimCandleDirection && close <= open) return false;
        double band = (i < lowerArray.Length) ? lowerArray[i] : lowerVal;
        return close >= (band + buffer);
    }

    switch (ReclaimMode)
    {
        case ReclaimModeEnum.SameBar:
            return ReclaimOk(index);

        case ReclaimModeEnum.NextBar:
            // previous bar breached, current bar reclaimed
            return index > 0 && Breach(index - 1) && Reclaim(index);

        case ReclaimModeEnum.AnyRecent:
        default:
            {
                int lookback = Math.Max(1, ReclaimLookbackBars);
                int start = Math.Max(0, index - lookback);

                for (int j = index; j >= start; j--)
                {
                    if (!Breach(j)) continue;
                    // Any reclaim between breach bar and now
                    for (int k = j; k <= index; k++)
                    {
                        if (Reclaim(k)) return true;
                    }
                }

                return false;
            }
    }
}

private bool IsReclaimSell(int index, double upperVal)
{
    if (!RequireReclaimConfirmation) return true;

    double buffer = ReclaimCloseBufferPips * Symbol.PipSize;

    bool Breach(int i)
    {
        if (i < 0 || i >= workingBars.Count) return false;
        double band = (i < upperArray.Length) ? upperArray[i] : upperVal;
        return workingBars.HighPrices[i] >= band;
    }

    bool Reclaim(int i)
    {
        if (i < 0 || i >= workingBars.Count) return false;
        double close = workingBars.ClosePrices[i];
        double open = workingBars.OpenPrices[i];
        if (RequireReclaimCandleDirection && close >= open) return false;
        double band = (i < upperArray.Length) ? upperArray[i] : upperVal;
        return close <= (band - buffer);
    }

    bool ReclaimOk(int i)
    {
        if (i < 0 || i >= workingBars.Count) return false;
        double close = workingBars.ClosePrices[i];
        double open = workingBars.OpenPrices[i];
        if (RequireReclaimCandleDirection && close >= open) return false;
        double band = (i < upperArray.Length) ? upperArray[i] : upperVal;
        return workingBars.HighPrices[i] >= band && close <= (band - buffer);
    }

    switch (ReclaimMode)
    {
        case ReclaimModeEnum.SameBar:
            return ReclaimOk(index);

        case ReclaimModeEnum.NextBar:
            return index > 0 && Breach(index - 1) && Reclaim(index);

        case ReclaimModeEnum.AnyRecent:
        default:
            {
                int lookback = Math.Max(1, ReclaimLookbackBars);
                int start = Math.Max(0, index - lookback);

                for (int j = index; j >= start; j--)
                {
                    if (!Breach(j)) continue;
                    for (int k = j; k <= index; k++)
                    {
                        if (Reclaim(k)) return true;
                    }
                }

                return false;
            }
    }
}

private void LogDecisionRow(int index, DateTime time, double bid, double ask,
                            double smoothed, double upperVal, double lowerVal,
                            bool slopeUp, bool slopeDown,
                            bool htfUp, bool htfDown,
                            bool trendBuy, bool trendSell,
                            bool recentBuyCross, bool recentSellCross,
                            string signal, string blockReason)
{
    try
    {
        if (!EnableDecisionLog || decisionLogWriter == null) return;
        if (DecisionLogIntervalBars <= 0) DecisionLogIntervalBars = 1;

        if (index % DecisionLogIntervalBars != 0) return;

        double envWidthPips = ComputeEnvelopeWidthPips(upperVal, lowerVal);
        double slopePips = ComputeSlopePipsPerBar(index);
        double spreadPips = GetSpreadPips();


        double atrPips = 0.0;
        double atrSmaVal = 0.0;
        double atrSpikeRatio = 0.0;
        if (atr != null && index < atr.Result.Count)
        {
            atrPips = atr.Result[index] / Symbol.PipSize;

            if (atrSma != null && index < atrSma.Result.Count)
            {
                atrSmaVal = atrSma.Result[index] / Symbol.PipSize;
                if (atrSma.Result[index] > 0)
                    atrSpikeRatio = atr.Result[index] / atrSma.Result[index];
            }
        }

        double adxVal = 0.0;
        if (adx != null && index < adx.ADX.Count)
            adxVal = adx.ADX[index];

        double barHigh = workingBars.HighPrices[index];
        double barLow = workingBars.LowPrices[index];
        double barClose = workingBars.ClosePrices[index];

        bool touchUpper = barHigh >= upperVal;
        bool touchLower = barLow <= lowerVal;

        bool reclaimBuy = IsReclaimBuy(index, lowerVal);
        bool reclaimSell = IsReclaimSell(index, upperVal);

        string row =
            $"{time:yyyy-MM-dd HH:mm:ss}," +
            $"{index}," +
            $"{bid:F5}," +
            $"{ask:F5}," +
            $"{spreadPips:F2}," +
            $"{smoothed:F5}," +
            $"{upperVal:F5}," +
            $"{lowerVal:F5}," +
            $"{envWidthPips:F1}," +
            $"{slopePips:F2}," +
            $"{(slopeUp ? 1 : 0)}," +
            $"{(slopeDown ? 1 : 0)}," +
            $"{(htfUp ? 1 : 0)}," +
            $"{(htfDown ? 1 : 0)}," +
            $"{(trendBuy ? 1 : 0)}," +
            $"{(trendSell ? 1 : 0)}," +
            $"{(recentBuyCross ? 1 : 0)}," +
            $"{(recentSellCross ? 1 : 0)}," +
            $"{barHigh:F5}," +
            $"{barLow:F5}," +
            $"{barClose:F5}," +
            $"{(touchUpper ? 1 : 0)}," +
            $"{(touchLower ? 1 : 0)}," +
            $"{(reclaimBuy ? 1 : 0)}," +
            $"{(reclaimSell ? 1 : 0)}," +
            $"{Positions.Count}," +
            $"{signal}," +
            $"\"{blockReason}\"," +
            $"{atrPips:F2}," +
            $"{atrSmaVal:F2}," +
            $"{atrSpikeRatio:F2}," +
            $"{adxVal:F1}," +
            $"{pauseTradingUntilBarIndex}," +
            $"{lastStopLossBarIndex}";

        lock (decisionLogLock)
        {
            decisionLogWriter.WriteLine(row);
        }

        // Flush occasionally to avoid data loss without killing performance.
        if (index % 500 == 0)
            FlushDecisionLog();
    }
    catch (Exception ex)
    {
        Print($"[DECISION LOG ERROR] Write failed: {ex.Message}");
    }
}

#endregion


        #region Helper Methods


        private bool IsOurPosition(Position position)
        {
            if (position == null || string.IsNullOrEmpty(position.Label))
                return false;

            return position.Label.StartsWith(BotLabel, StringComparison.Ordinal);
        }

        private bool IsRangePosition(Position position)
        {
            return position != null && !string.IsNullOrEmpty(position.Label) && position.Label.Contains(":RANGE");
        }

        private bool IsTrendPosition(Position position)
        {
            // Legacy label without suffix is treated as TREND
            return position != null && !string.IsNullOrEmpty(position.Label) &&
                   (!position.Label.Contains(":") || position.Label.Contains(":TREND"));
        }

        private string GetTradeLabelForOrder(TradeType tradeType)
        {
            if (StrategyMode == StrategyModeEnum.AdaptiveRegime && EnableAdaptiveEngine)
            {
                var tag = (currentRegime == RegimeStateEnum.Range) ? "RANGE" : "TREND";
                return $"{BotLabel}:{tag}";
            }
            return BotLabel;
        }

        // Trace logging helpers
        private long NewTraceId() => _nextTraceId++;
        
        private void MapTraceToPosition(long traceId, long positionId)
        {
            _traceToPosition[traceId] = positionId;
            _positionToTrace[positionId] = traceId;
        }
        
        private long GetTraceId(long positionId)
        {
            return _positionToTrace.TryGetValue(positionId, out long traceId) ? traceId : 0;
        }
        
        private double GetRiskPctForRegime(RegimeStateEnum regime)
        {
            if (!UseRegimeBasedSizing)
                return RiskPercentOfEquity;
                
            var m = regime switch
            {
                RegimeStateEnum.TrendUp => RiskMultiplierTrend,
                RegimeStateEnum.TrendDown => RiskMultiplierTrend,
                RegimeStateEnum.Range => RiskMultiplierRange,
                RegimeStateEnum.Transition => RiskMultiplierTransition,
                RegimeStateEnum.HighVol => 0.0,
                _ => RiskMultiplierTransition
            };
            return RiskPercentOfEquity * m;
        }


        private double GetAdxValue(int index)
        {
            if (adx != null && index >= 0 && index < adx.ADX.Count)
                return adx.ADX[index];
            return double.NaN;
        }

        private double ComputeSlopeAtrRatioPerBar(int index, int lookbackBars)
        {
            int lb = Math.Max(1, lookbackBars);
            if (index - lb < 0)
                return 0;

            double atrVal = (atr != null && index < atr.Result.Count) ? atr.Result[index] : 0;
            if (atrVal <= 0)
                return 0;

            double slope = (smoothedCore[index] - smoothedCore[index - lb]) / lb;
            return Math.Abs(slope) / atrVal;
        }

        #region v25 Methods

        /// <summary>
        /// v25: Efficiency Ratio (0..1) - measures how "clean" the price movement is
        /// High ER = trending, Low ER = choppy
        /// </summary>
        private double EfficiencyRatio(int period)
        {
            int count = workingBars.ClosePrices.Count;
            if (count < period + 2) return 0;

            int i0 = count - 1;
            int i1 = i0 - period;

            double net = Math.Abs(workingBars.ClosePrices[i0] - workingBars.ClosePrices[i1]);
            double sum = 0;
            for (int i = i1 + 1; i <= i0; i++)
                sum += Math.Abs(workingBars.ClosePrices[i] - workingBars.ClosePrices[i - 1]);

            return sum <= 0 ? 0 : net / sum;
        }

        /// <summary>
        /// v25: Check if ADX has been rising for the specified number of bars
        /// </summary>
        private bool AdxIsRising(int bars)
        {
            if (bars <= 0 || adx == null) return true;
            int count = adx.ADX.Count;
            if (count < bars + 2) return true;

            for (int k = 0; k < bars; k++)
            {
                int idx = count - 1 - k;
                int idxPrev = idx - 1;
                if (idx < 1 || idxPrev < 0) return true;
                if (adx.ADX[idx] <= adx.ADX[idxPrev]) return false;
            }
            return true;
        }

        /// <summary>
        /// v25: Compute a Trend Quality Score (0..1) combining:
        /// - Efficiency Ratio (price movement cleanliness)
        /// - DI separation (directional strength)
        /// - ADX rising (momentum building)
        /// </summary>
        private double TrendScore()
        {
            if (adx == null) return 1.0; // No ADX = allow all

            double diPlus = adx.DIPlus.LastValue;
            double diMinus = adx.DIMinus.LastValue;
            double diDelta = Math.Abs(diPlus - diMinus);

            double er = EfficiencyRatio(ErPeriod); // 0..1

            // Normalize DI delta into 0..1-ish (based on DiDeltaMin threshold)
            double diScore = DiDeltaMin > 0 ? Math.Min(1.0, diDelta / DiDeltaMin) : 1.0;

            // ADX rising component (binary: 0 or 1)
            double adxRisingScore = AdxIsRising(AdxRisingBars) ? 1.0 : 0.0;

            // Weighted blend
            return 0.45 * er + 0.35 * diScore + 0.20 * adxRisingScore;
        }

        /// <summary>
        /// v25: Update chop lock state - tracks regime oscillations and triggers cooldown
        /// </summary>
        private void UpdateChopLock(RegimeStateEnum r)
        {
            if (!EnableChopLock) return;

            _regimeHistory.Enqueue(r);
            while (_regimeHistory.Count > ChopWindowBars)
                _regimeHistory.Dequeue();

            int changes = 0;
            RegimeStateEnum? prev = null;
            foreach (var x in _regimeHistory)
            {
                if (prev.HasValue && x != prev.Value) changes++;
                prev = x;
            }

            if (changes >= MaxRegimeChanges)
            {
                _chopCooldownLeft = ChopCooldownBars;
                Print($"[v25 CHOP_LOCK] {changes} regime changes in {ChopWindowBars} bars -> cooldown {ChopCooldownBars} bars");
            }
        }

        /// <summary>
        /// v25: Check if chop lock is active (blocks entries)
        /// </summary>
        private bool IsChopLocked()
        {
            if (!EnableChopLock) return false;
            if (_chopCooldownLeft > 0)
            {
                _chopCooldownLeft--;
                return true;
            }
            return false;
        }

        /// <summary>
        /// v25: Get regime-appropriate BE threshold (in R multiples)
        /// </summary>
        private double GetV25BeThreshold(RegimeStateEnum regime)
        {
            switch (regime)
            {
                case RegimeStateEnum.TrendUp:
                case RegimeStateEnum.TrendDown:
                    return V25TrendBeAfterR;
                case RegimeStateEnum.Range:
                    return V25RangeBeAfterR;
                default: // Transition, HighVol
                    return V25ChopBeAfterR;
            }
        }

        /// <summary>
        /// v25: Get regime-appropriate time stop (in bars)
        /// </summary>
        private int GetV25TimeStopBars(RegimeStateEnum regime)
        {
            switch (regime)
            {
                case RegimeStateEnum.TrendUp:
                case RegimeStateEnum.TrendDown:
                    return TrendTimeStopBars; // 0 = disabled for trends
                case RegimeStateEnum.Range:
                    return V25RangeTimeStopBars;
                default: // Transition, HighVol
                    return ChopTimeStopBars;
            }
        }

        /// <summary>
        /// v25: Update MFE/MAE for a position
        /// </summary>
        private void UpdateV25MfeMae(Position position, int barIndex)
        {
            if (!_v25Stats.TryGetValue(position.Id, out var stats))
                return;

            double entryPrice;
            if (!entryPrices.TryGetValue(position.Id, out entryPrice))
                entryPrice = position.EntryPrice;

            double currentPrice = position.TradeType == TradeType.Buy ? Symbol.Bid : Symbol.Ask;
            double priceDiff = position.TradeType == TradeType.Buy 
                ? currentPrice - entryPrice 
                : entryPrice - currentPrice;
            double pipsDiff = priceDiff / Symbol.PipSize;

            // Update MFE (max favorable)
            if (pipsDiff > stats.MfePips)
                stats.MfePips = pipsDiff;

            // Update MAE (max adverse - stored as positive for easier reading)
            if (pipsDiff < 0 && Math.Abs(pipsDiff) > stats.MaePips)
                stats.MaePips = Math.Abs(pipsDiff);

            stats.BarsHeld = barIndex - (positionOpenBarIndex.TryGetValue(position.Id, out var openBar) ? openBar : barIndex);
        }

        /// <summary>
        /// v25: Position opened event handler
        /// </summary>
        private void OnPositionOpenedV25(PositionOpenedEventArgs args)
        {
            var p = args.Position;
            if (!IsOurPosition(p)) return;

            double ts = TrendScore();
            double diPlus = adx?.DIPlus.LastValue ?? 0;
            double diMinus = adx?.DIMinus.LastValue ?? 0;
            double adxVal = adx?.ADX.LastValue ?? 0;

            _v25Stats[p.Id] = new V25TradeStats
            {
                MfePips = 0,
                MaePips = 0,
                BarsHeld = 0,
                TrendScore = ts,
                DiPlus = diPlus,
                DiMinus = diMinus,
                AdxAtEntry = adxVal,
                RegimeAtEntry = currentRegime
            };

            Print($"[v25 OPEN] id={p.Id} type={p.TradeType} entry={p.EntryPrice:F2} regime={currentRegime} " +
                  $"ts={ts:F2} adx={adxVal:F1} di+={diPlus:F1} di-={diMinus:F1}");
        }

        /// <summary>
        /// v25: Position closed event handler (enhanced logging)
        /// </summary>
        private void OnPositionClosedV25(PositionClosedEventArgs args)
        {
            var p = args.Position;
            if (!IsOurPosition(p)) return;

            if (_v25Stats.TryGetValue(p.Id, out var stats))
            {
                string exitReason = "UNKNOWN";
                if (positionExitReason.TryGetValue(p.Id, out var reason))
                    exitReason = reason;

                Print($"[v25 CLOSE] id={p.Id} gp={p.GrossProfit:F2} np={p.NetProfit:F2} " +
                      $"mfePips={stats.MfePips:F1} maePips={stats.MaePips:F1} bars={stats.BarsHeld} " +
                      $"regime={stats.RegimeAtEntry} ts={stats.TrendScore:F2} reason={exitReason}");

                _v25Stats.Remove(p.Id);
            }
        }

        #endregion

        private RegimeStateEnum EvaluateRegimeRaw(int index, double upperVal, double lowerVal)
        {
            double adxVal = GetAdxValue(index);
            double slopeAtr = ComputeSlopeAtrRatioPerBar(index, Math.Max(1, SlopeConfirmBars));

            double atrVal = (atr != null && index < atr.Result.Count) ? atr.Result[index] : 0;
            double atrSmaVal = (atrSma != null && index < atrSma.Result.Count) ? atrSma.Result[index] : atrVal;
            double atrSpike = (atrSmaVal > 0) ? atrVal / atrSmaVal : 1.0;

            if (BlockHighVolatilityRegime && atrSpike > MaxAtrSpikeRatio)
                return RegimeStateEnum.HighVol;

            // Direction by most recent slope sign
            double delta = smoothedCore[index] - smoothedCore[index - 1];
            bool up = delta > 0;
            bool down = delta < 0;

            bool trendByAdx = !double.IsNaN(adxVal) ? adxVal >= RegimeTrendAdxMin : slopeAtr >= RegimeTrendMinSlopeAtrRatioPerBar;
            bool rangeByAdx = !double.IsNaN(adxVal) ? adxVal <= RegimeRangeAdxMax : slopeAtr <= RegimeRangeMaxSlopeAtrRatioPerBar;

            if (trendByAdx && slopeAtr >= RegimeTrendMinSlopeAtrRatioPerBar)
            {
                if (up) return RegimeStateEnum.TrendUp;
                if (down) return RegimeStateEnum.TrendDown;
            }

            if (rangeByAdx && slopeAtr <= RegimeRangeMaxSlopeAtrRatioPerBar)
                return RegimeStateEnum.Range;

            return RegimeStateEnum.Transition;
        }

        private void UpdateAdaptiveRegime(int index, double smoothed, double upperVal, double lowerVal)
        {
            var raw = EvaluateRegimeRaw(index, upperVal, lowerVal);

            if (raw == currentRegime)
            {
                pendingRegime = raw;
                pendingRegimeBars = 0;
                return;
            }

            if (raw != pendingRegime)
            {
                pendingRegime = raw;
                pendingRegimeBars = 1;
                return;
            }

            pendingRegimeBars++;

            if (pendingRegimeBars >= RegimeConfirmBars)
            {
                var oldRegime = currentRegime;
                currentRegime = pendingRegime;
                pendingRegimeBars = 0;
                Print($"[REGIME_CHANGE] {oldRegime} -> {currentRegime} at bar {index}");
                
                // Log regime change
                if (traceLogger != null && TraceLevel >= 1)
                {
                    double atrPrice = index < atr.Result.Count ? atr.Result[index] : double.NaN;
                    double atrPips = !double.IsNaN(atrPrice) ? atrPrice / Symbol.PipSize : double.NaN;
                    double adxVal = (adx != null && index < adx.ADX.Count) ? adx.ADX[index] : double.NaN;
                    double widthPips = (upperVal - lowerVal) / Symbol.PipSize;
                    double widthAtr = !double.IsNaN(atrPrice) && atrPrice > 0 ? (upperVal - lowerVal) / atrPrice : 0;
                    
                    double slopePips = 0;
                    double slopeAtr = 0;
                    if (index >= 1 && index < smoothedCore.Length)
                    {
                        double slopePrice = Math.Abs(smoothedCore[index] - smoothedCore[index - 1]);
                        slopePips = slopePrice / Symbol.PipSize;
                        slopeAtr = !double.IsNaN(atrPrice) && atrPrice > 0 ? slopePrice / atrPrice : 0;
                    }
                    
                    string htfBias = "NEUTRAL";
                    if (EnableHTFFilter && htfBars != null)
                    {
                        int htfIndex = htfBars.Count - 1;
                        if (htfIndex >= 2 && htfIndex < htfSmoothed.Length)
                        {
                            bool htfUp = IsSlopeUpMTF(htfIndex, htfSmoothed);
                            bool htfDown = IsSlopeDownMTF(htfIndex, htfSmoothed);
                            htfBias = htfUp ? "UP" : (htfDown ? "DOWN" : "NEUTRAL");
                        }
                    }
                    
                    traceLogger.Log(
                        Server.Time, Symbol.Name, workingTimeframe, index, "REGIME_CHANGE", 0, 0,
                        currentRegime, 0, adxVal, atrPips, widthPips, widthAtr, slopePips, slopeAtr, htfBias,
                        "", "", 0, 0, 0, 0, 0,
                        "", 0, "", 0, 0, 0, 0, 0,
                        0, 0, 0, 0, 0, 0, 0,
                        "", 0, 0, $"{oldRegime}->{currentRegime}"
                    );
                }
            }
        }

        private void ResizeArraysIfNeeded(int index)
        {
            int neededSize = index + 1;
            
            if (neededSize > smoothedCore.Length)
            {
                Array.Resize(ref smoothedCore, neededSize);
                Array.Resize(ref upperArray, neededSize);
                Array.Resize(ref lowerArray, neededSize);
                Array.Resize(ref emaArray, neededSize);
            }
        }

        #endregion

        #region Timeframe Setup

        private void SetupWorkingTimeframe()
        {
            if (string.IsNullOrEmpty(TimeframeParam) || TimeframeParam.Equals("Current", StringComparison.OrdinalIgnoreCase))
            {
                workingBars = Bars;
                workingTimeframe = TimeFrame;
            }
            else
            {
                TimeFrame selectedTf = ParseTimeFrame(TimeframeParam);
                if (selectedTf != null)
                {
                    workingBars = MarketData.GetBars(selectedTf);
                    workingTimeframe = selectedTf;
                }
                else
                {
                    Print($"Invalid timeframe '{TimeframeParam}', using current chart timeframe");
                    workingBars = Bars;
                    workingTimeframe = TimeFrame;
                }
            }
        }

        private TimeFrame ParseTimeFrame(string tfString)
        {
            tfString = tfString.Trim().ToLower();
            
            switch (tfString)
            {
                case "m1":
                case "1m":
                case "minute1":
                    return TimeFrame.Minute;
                case "m5":
                case "5m":
                case "minute5":
                    return TimeFrame.Minute5;
                case "m15":
                case "15m":
                case "minute15":
                    return TimeFrame.Minute15;
                case "m30":
                case "30m":
                case "minute30":
                    return TimeFrame.Minute30;
                case "h1":
                case "1h":
                case "hour1":
                    return TimeFrame.Hour;
                case "h4":
                case "4h":
                case "hour4":
                    return TimeFrame.Hour4;
                case "d1":
                case "1d":
                case "daily":
                    return TimeFrame.Daily;
                case "w1":
                case "1w":
                case "weekly":
                    return TimeFrame.Weekly;
                case "mn1":
                case "1mn":
                case "monthly":
                    return TimeFrame.Monthly;
                default:
                    return null;
            }
        }

        #endregion

        #region Tick Data Logging

        private void InitializeTickDataCSV()
        {
            try
            {
                EnsureRunLogFolder();
                if (!Directory.Exists(LogFolder))
                {
                    Directory.CreateDirectory(LogFolder);
                }
                
                // Include timeframe and milliseconds to prevent conflicts between multiple instances
                string timestamp = runStartWallClockUtc.ToString("yyyyMMdd_HHmmss");
                string timeframeName = TimeFrame.ToString().Replace(" ", "");
                tickDataCsvPath = Path.Combine(LogFolder, $"tick_data_{Symbol.Name}_{timeframeName}_{timestamp}.csv");
                
                StringBuilder header = new StringBuilder();
                header.AppendLine("Time,Signal,HTF_SmoothColor,LTF_SmoothColor,Situation,EnvelopeUpper,EnvelopeLower,CurrentPrice,EMA");
                
                lock (tickLogLock)
                {
                    File.WriteAllText(tickDataCsvPath, header.ToString());
                }
                
                Print($"[TICK LOG] Initialized: {tickDataCsvPath}");
            }
            catch (Exception ex)
            {
                Print($"[TICK LOG ERROR] Init failed: {ex.Message}");
            }
        }

        private void LogTickData(DateTime time, string signal, string htfSmoothColor, string ltfSmoothColor, string situation, double envelopeUpper, double envelopeLower, double currentPrice, double ema)
        {
            try
            {
                if (string.IsNullOrEmpty(tickDataCsvPath)) return;
                
                StringBuilder row = new StringBuilder();
                row.Append($"{time:yyyy-MM-dd HH:mm:ss.fff},");
                row.Append($"{signal},");
                row.Append($"{htfSmoothColor},");
                row.Append($"{ltfSmoothColor},");
                row.Append($"{situation},");
                row.Append($"{envelopeUpper:F5},");
                row.Append($"{envelopeLower:F5},");
                row.Append($"{currentPrice:F5},");
                row.AppendLine($"{ema:F5}");
                
                lock (tickLogLock)
                {
                    File.AppendAllText(tickDataCsvPath, row.ToString());
                }
            }
            catch (Exception ex)
            {
                Print($"[TICK LOG ERROR] Write failed: {ex.Message}");
            }
        }

        #endregion

        #region CSV Logging System

        private void InitializeTradeLogging(Position p, double entry, double sl, List<double> fibPrices)
        {
            try
            {
                DateTime openTime = Server.Time;
                tradeOpenTimes[p.Id] = openTime;
                eventCounters[p.Id] = 0;
                snapshotCounters[p.Id] = 0;
                lastSnapshotTimes[p.Id] = openTime;

                if (!Directory.Exists(LogFolder))
                {
                    Directory.CreateDirectory(LogFolder);
                    Print($"[LOG] Created base directory: {LogFolder}");
                }

                string folderName = $"Trade_{p.Id}_{openTime:yyyy-MM-dd_HHmmss}";
                string tradeFolderPath = Path.Combine(LogFolder, folderName);
                
                if (!Directory.Exists(tradeFolderPath))
                    Directory.CreateDirectory(tradeFolderPath);

                tradeLogFolders[p.Id] = tradeFolderPath;

                InitializeMasterCSV(tradeFolderPath);
                InitializeEventsCSV(tradeFolderPath);
                InitializeSnapshotsCSV(tradeFolderPath);

                Print($"[LOG] Folder created: {tradeFolderPath}");
            }
            catch (Exception ex)
            {
                Print($"[LOG ERROR] Init failed: {ex.Message}");
            }
        }

        private void InitializeMasterCSV(string folder)
        {
            string csvPath = Path.Combine(folder, "trade_master.csv");
            if (File.Exists(csvPath)) return;

            StringBuilder header = new StringBuilder();
            header.AppendLine("TradeID,OpenTime,CloseTime,Symbol,Direction,EntryPrice,LotSize,InitialSL,SLPips," +
                            "Bandwidth,Multiplier,EMAPeriod,HTFFilter," +
                            "Fib1,Fib2,Fib3,Fib4,Fib5," +
                            "FibsReached,FinalSL,ClosePrice,CloseReason,GrossProfit,NetProfit,TotalPips,DurationMinutes");
            
            lock (this)
            {
                if (!File.Exists(csvPath))
                    File.WriteAllText(csvPath, header.ToString());
            }
        }

        private void InitializeEventsCSV(string folder)
        {
            string csvPath = Path.Combine(folder, "trade_events.csv");
            if (File.Exists(csvPath)) return;

            StringBuilder header = new StringBuilder();
            header.AppendLine("EventID,TradeID,EventTime,EventType,CurrentPrice,Action,OldValue,NewValue," +
                            "VolumeChanged,VolumeRemaining,FibsHit,PartialProfit,UnrealizedPL,Screenshot");
            
            lock (this)
            {
                if (!File.Exists(csvPath))
                    File.WriteAllText(csvPath, header.ToString());
            }
        }

        private void InitializeSnapshotsCSV(string folder)
        {
            string csvPath = Path.Combine(folder, "market_snapshots.csv");
            if (File.Exists(csvPath)) return;

            StringBuilder header = new StringBuilder();
            header.AppendLine("SnapshotID,TradeID,SnapshotTime,CurrentPrice,HighSinceEntry,LowSinceEntry," +
                            "Smoothed,EMA,Spread,CurrentSL,DistanceToSLPips," +
                            "NextFiboTarget,DistanceToFiboPips,UnrealizedPL,VolumeRemaining,Screenshot");
            
            lock (this)
            {
                if (!File.Exists(csvPath))
                    File.WriteAllText(csvPath, header.ToString());
            }
        }

        private void LogTradeEntry(Position p, double entry, double sl, List<double> fibPrices)
        {
            try
            {
                if (!tradeLogFolders.ContainsKey(p.Id)) return;

                string csvPath = Path.Combine(tradeLogFolders[p.Id], "trade_master.csv");
                int i = workingBars.Count - 1;

                StringBuilder row = new StringBuilder();
                row.Append($"{p.Id},");
                row.Append($"{Server.Time:yyyy-MM-dd HH:mm:ss},");
                row.Append(","); // CloseTime (empty)
                row.Append($"{Symbol.Name},");
                row.Append($"{(p.TradeType == TradeType.Buy ? "BUY" : "SELL")},");
                row.Append($"{entry:F5},");
                double lots = positionLots.ContainsKey(p.Id) ? positionLots[p.Id] : OrderAmount;
                row.Append($"{lots:F2},");
                row.Append($"{sl:F5},");
                row.Append($"{Math.Abs(entry - sl) / Symbol.PipSize:F1},");
                row.Append($"{Bandwidth},");
                row.Append($"{Multiplier:F2},");
                row.Append($"{EmaPeriod},");
                row.Append($"{EnableHTFFilter},");
                
                for (int k = 0; k < 5; k++)
                    row.Append($"{(k < fibPrices.Count ? fibPrices[k].ToString("F5") : "")},");
                
                row.AppendLine(",,,,,,"); // Empty fields for close data

                lock (this)
                {
                    File.AppendAllText(csvPath, row.ToString());
                }
            }
            catch (Exception ex)
            {
                Print($"[LOG ERROR] LogEntry: {ex.Message}");
            }
        }

        
        private void LogEvent(long posId, string eventType, string action)
        {
            // Convenience overload for adaptive engine
            LogEvent(posId, eventType, Symbol.Bid, action,
                     0, 0, 0, 0, 0, 0, 0);
        }

private void LogEvent(long posId, string eventType, double price, string action, 
                             double oldVal, double newVal, long volChanged, long volRemaining, 
                             int fibsHit, double partialProfit, double unrealizedPL)
        {
            try
            {
                if (!tradeLogFolders.ContainsKey(posId)) return;

                string csvPath = Path.Combine(tradeLogFolders[posId], "trade_events.csv");
                eventCounters[posId]++;

                StringBuilder row = new StringBuilder();
                row.Append($"{eventCounters[posId]},");
                row.Append($"{posId},");
                row.Append($"{Server.Time:yyyy-MM-dd HH:mm:ss},");
                row.Append($"{eventType},");
                row.Append($"{price:F5},");
                row.Append($"\"{action}\",");
                row.Append($"{oldVal:F5},");
                row.Append($"{newVal:F5},");
                row.Append($"{volChanged},");
                row.Append($"{volRemaining},");
                row.Append($"{fibsHit},");
                row.Append($"{partialProfit:F2},");
                row.Append($"{unrealizedPL:F2},");
                row.AppendLine();

                lock (this)
                {
                    File.AppendAllText(csvPath, row.ToString());
                }
            }
            catch (Exception ex)
            {
                Print($"[LOG ERROR] LogEvent: {ex.Message}");
            }
        }

        private void LogTradeClose(Position p, string closeReason, double closePrice)
        {
            try
            {
                if (!tradeLogFolders.ContainsKey(p.Id)) return;

                string csvPath = Path.Combine(tradeLogFolders[p.Id], "trade_master.csv");
                string[] lines = File.ReadAllLines(csvPath);
                
                if (lines.Length < 2) return; // Only header exists

                string[] parts = lines[1].Split(',');
                if (parts.Length < 13) return;

                DateTime openTime = tradeOpenTimes.ContainsKey(p.Id) ? tradeOpenTimes[p.Id] : Server.Time;
                double duration = (Server.Time - openTime).TotalMinutes;
                int fibsReached = fibLevelsHit.ContainsKey(p.Id) ? fibLevelsHit[p.Id] : 0;
                double finalSL = p.StopLoss ?? 0;
                double totalPips = (closePrice - p.EntryPrice) * (p.TradeType == TradeType.Buy ? 1 : -1) / Symbol.PipSize;

                parts[2] = Server.Time.ToString("yyyy-MM-dd HH:mm:ss"); // CloseTime
                parts[18] = fibsReached.ToString(); // FibsReached
                parts[19] = finalSL.ToString("F5"); // FinalSL
                parts[20] = closePrice.ToString("F5"); // ClosePrice
                parts[21] = $"\"{closeReason}\""; // CloseReason
                parts[22] = p.GrossProfit.ToString("F2"); // GrossProfit
                parts[23] = p.NetProfit.ToString("F2"); // NetProfit
                parts[24] = totalPips.ToString("F1"); // TotalPips
                parts[25] = duration.ToString("F0"); // DurationMinutes

                lines[1] = string.Join(",", parts);

                lock (this)
                {
                    File.WriteAllLines(csvPath, lines);
                }

                Print($"[LOG] Trade master updated with close data");
            }
            catch (Exception ex)
            {
                Print($"[LOG ERROR] LogClose: {ex.Message}");
            }
        }

        private void CaptureScreenshot(long posId, string eventTag)
        {
            try
            {
                if (IsBacktesting) return;
                if (!tradeLogFolders.ContainsKey(posId)) return;

                BeginInvokeOnMainThread(() =>
                {
                    try
                    {
                        byte[] chartshot = Chart.TakeChartshot();
                        if (chartshot != null && chartshot.Length > 0)
                        {
                            string filename = $"{posId}_{eventTag}_{Server.Time:yyyyMMdd_HHmmss}.png";
                            string filepath = Path.Combine(tradeLogFolders[posId], filename);
                            File.WriteAllBytes(filepath, chartshot);
                            Print($"[LOG] Screenshot: {filename}");
                        }
                    }
                    catch (Exception ex)
                    {
                        Print($"[LOG ERROR] Screenshot failed: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                Print($"[LOG ERROR] Screenshot outer: {ex.Message}");
            }
        }

        private string DetermineCloseReason(Position p, string eventReason)
{
    // If we explicitly forced a close (early invalidation), keep that reason.
    if (forcedCloseReasons.ContainsKey(p.Id))
        return forcedCloseReasons[p.Id];

    int fibs = fibLevelsHit.ContainsKey(p.Id) ? fibLevelsHit[p.Id] : 0;

    // Prefer the platform reason when available
    if (!string.IsNullOrEmpty(eventReason) && eventReason.IndexOf("Stop", StringComparison.OrdinalIgnoreCase) >= 0)
        return fibs > 0 ? $"SL_AFTER_FIB{fibs}" : "STOP_LOSS";

    if (!string.IsNullOrEmpty(eventReason) && eventReason.IndexOf("Take", StringComparison.OrdinalIgnoreCase) >= 0)
        return "TAKE_PROFIT";

    if (fibs >= SubOrders)
        return $"ALL_FIBS_HIT_FIB{fibs}";

    if (fibs > 0)
        return $"PARTIAL_FIB{fibs}";

    return "BOT_CLOSE";
}
#endregion

        #region OnStop

        protected override void OnStop()
        {
            try
            {
                Print("=== NadarayaWatsonEnvelopeRobot v30 STOPPED ===");
                Print($"Tick data saved to: {tickDataCsvPath}");
                Print($"Total historical signals: {historicalSignals.Count}");
                
                // v30: Cleanup combined log resources
                try { CleanupV30CombinedLog(); } catch { }
                
                // v29: Cleanup VCE resources
                try { CleanupVCE(); } catch { }
                
                // Dispose trace logger first
                try { traceLogger?.Dispose(); } catch { }
                
                // Flush and close decision log
                try 
                { 
                    FlushDecisionLog();
                    CloseDecisionLog();
                } catch { }
                
                // Analyze signal data by regime (wrapped to prevent hanging)
                try 
                { 
                    AnalyzeSignalsByRegime(); 
                } 
                catch (Exception ex) 
                { 
                    Print($"Error in signal analysis: {ex.Message}"); 
                }
                
                Print("=== CLEANUP COMPLETE - EXITING ===");
            }
            catch (Exception ex)
            {
                Print($"ERROR in OnStop: {ex.Message}");
            }
        }
        
        private void MarkSignalBlocked(string reason)
        {
            if (allSignals.Count > 0)
            {
                var lastSignal = allSignals[allSignals.Count - 1];
                if (!lastSignal.WasBlocked && !lastSignal.WasExecuted)
                {
                    lastSignal.WasBlocked = true;
                    lastSignal.BlockReason = reason;
                }
            }
        }
        
        private void MarkSignalFilterBlocked(string filterReason)
        {
            if (allSignals.Count > 0)
            {
                var lastSignal = allSignals[allSignals.Count - 1];
                if (!lastSignal.WasBlocked && !lastSignal.WasExecuted)
                {
                    lastSignal.WasBlocked = true;
                    lastSignal.FilterBlockReason = filterReason;
                    lastSignal.BlockReason = "FILTER_BLOCK";
                }
            }
        }
        
        // v30: Mark signal as executed when trade is placed
        private void MarkSignalExecuted()
        {
            if (allSignals.Count > 0)
            {
                var lastSignal = allSignals[allSignals.Count - 1];
                if (!lastSignal.WasBlocked && !lastSignal.WasExecuted)
                {
                    lastSignal.WasExecuted = true;
                }
            }
        }
        
        private void AnalyzeSignalsByRegime()
        {
            Print("\\n╔══════════════════════════════════════════════════════════════════════════════╗");
            Print("║                     SIGNAL ANALYSIS BY REGIME                                ║");
            Print("╚══════════════════════════════════════════════════════════════════════════════╝\\n");
            
            var regimeGroups = allSignals.GroupBy(s => s.Regime);
            
            foreach (var group in regimeGroups.OrderBy(g => g.Key.ToString()))
            {
                var regime = group.Key;
                var signals = group.ToList();
                
                var buySignals = signals.Where(s => s.SignalType == "BUY_CROSS").ToList();
                var sellSignals = signals.Where(s => s.SignalType == "SELL_CROSS").ToList();
                
                var blockedBuy = buySignals.Count(s => s.WasBlocked);
                var blockedSell = sellSignals.Count(s => s.WasBlocked);
                var executedBuy = buySignals.Count(s => s.WasExecuted);
                var executedSell = sellSignals.Count(s => s.WasExecuted);
                
                Print($"▼ REGIME: {regime}");
                Print($"  ├─ BUY Signals:  {buySignals.Count} total | {executedBuy} executed | {blockedBuy} blocked ({(blockedBuy*100.0/(buySignals.Count+0.001)):F1}%)");
                Print($"  └─ SELL Signals: {sellSignals.Count} total | {executedSell} executed | {blockedSell} blocked ({(blockedSell*100.0/(sellSignals.Count+0.001)):F1}%)\\n");
                
                // Show top block reasons for this regime
                var blockReasons = signals.Where(s => s.WasBlocked)
                    .GroupBy(s => s.BlockReason)
                    .OrderByDescending(g => g.Count())
                    .Take(3);
                    
                if (blockReasons.Any())
                {
                    Print($"     Top Block Reasons:");
                    foreach (var reason in blockReasons)
                    {
                        Print($"       • {reason.Key}: {reason.Count()} times");
                    }
                    Print("");
                }
            }
            
            // Overall stats
            Print("\\n╔══════════════════════════════════════════════════════════════════════════════╗");
            Print("║                          OVERALL STATISTICS                                  ║");
            Print("╚══════════════════════════════════════════════════════════════════════════════╝\\n");
            
            var totalSignals = allSignals.Count;
            var totalBlocked = allSignals.Count(s => s.WasBlocked);
            var totalExecuted = allSignals.Count(s => s.WasExecuted);
            var blockRate = (totalBlocked * 100.0 / (totalSignals + 0.001));
            var execRate = (totalExecuted * 100.0 / (totalSignals + 0.001));
            
            Print($"Total Signals Detected: {totalSignals}");
            Print($"  ├─ Executed: {totalExecuted} ({execRate:F1}%)");
            Print($"  └─ Blocked:  {totalBlocked} ({blockRate:F1}%)\\n");
            
            // FILTER BLOCK ANALYSIS - THE KEY INSIGHT!
            Print("\\n╔══════════════════════════════════════════════════════════════════════════════╗");
            Print("║                       FILTER BLOCK ANALYSIS                                  ║");
            Print("╚══════════════════════════════════════════════════════════════════════════════╝\\n");
            
            var regimeBlocked = allSignals.Where(s => s.WasBlocked && s.BlockReason != "FILTER_BLOCK").ToList();
            var filterBlocked = allSignals.Where(s => s.WasBlocked && s.BlockReason == "FILTER_BLOCK").ToList();
            var passedAll = allSignals.Where(s => !s.WasBlocked && !s.WasExecuted).ToList();
            
            Print($"Signals blocked by REGIME filter: {regimeBlocked.Count} ({(regimeBlocked.Count*100.0/(totalSignals+0.001)):F1}%)");
            Print($"Signals blocked by ENTRY FILTERS: {filterBlocked.Count} ({(filterBlocked.Count*100.0/(totalSignals+0.001)):F1}%)");
            Print($"Signals passed all filters: {passedAll.Count} ({(passedAll.Count*100.0/(totalSignals+0.001)):F1}%)");
            Print($"Signals executed: {totalExecuted} ({execRate:F1}%)\\n");
            
            // Show specific filter block breakdown
            if (filterBlocked.Any())
            {
                Print("\\n▼ ENTRY FILTER BREAKDOWN:\\n");
                var filterReasons = filterBlocked
                    .Where(s => !string.IsNullOrEmpty(s.FilterBlockReason))
                    .GroupBy(s => s.FilterBlockReason)
                    .OrderByDescending(g => g.Count());
                    
                int rank = 1;
                foreach (var reason in filterReasons)
                {
                    var pct = (reason.Count() * 100.0 / filterBlocked.Count);
                    Print($"  {rank}. {reason.Key}: {reason.Count()} signals ({pct:F1}%)");
                    rank++;
                }
            }
            
            // Regime effectiveness analysis
            Print("\\n╔══════════════════════════════════════════════════════════════════════════════╗");
            Print("║                    REGIME FILTER EFFECTIVENESS                               ║");
            Print("╚══════════════════════════════════════════════════════════════════════════════╝\\n");
            
            Print("  If a regime blocks trades that would have been profitable, the filter is HURTING.");
            Print("  If a regime blocks trades that would have been losers, the filter is HELPING.\\n");
            
            var wrongRegimeBlocks = regimeBlocked.Where(s => 
                s.BlockReason.Contains("WRONG_REGIME") || s.BlockReason.Contains("blocks"));
                
            if (wrongRegimeBlocks.Any())
            {
                Print($"  Signals blocked by 'wrong regime': {wrongRegimeBlocks.Count()}");
                foreach (var regimeType in wrongRegimeBlocks.GroupBy(s => s.BlockReason))
                {
                    Print($"    • {regimeType.Key}: {regimeType.Count()} signals");
                }
            }
            
            Print("\\n" + new string('═', 80) + "\\n");
        }

        #endregion

        #region v30 Combined Logging (EVAL + CLOSE)

        /// <summary>
        /// v30: Initialize combined log file for EVAL and CLOSE rows
        /// This enables linking entry evaluations to trade outcomes
        /// </summary>
        private void InitializeV30CombinedLog()
        {
            if (!EnableV30CombinedLog)
                return;
                
            try
            {
                Directory.CreateDirectory(VCELogFolder);
                var logPath = Path.Combine(VCELogFolder, $"v30_combined_{RunTag}_{runStartWallClockUtc:yyyyMMdd_HHmmss}.csv");
                _v30CombinedLogWriter = new StreamWriter(logPath, true, Encoding.UTF8);
                
                // Write header with all columns for both EVAL and CLOSE rows
                _v30CombinedLogWriter.WriteLine(string.Join(",",
                    "RowType",          // EVAL or CLOSE
                    "EvalId",           // Links EVAL to CLOSE
                    "Time",             // Timestamp
                    "BarIndex",         // Bar number
                    "SignalTag",        // TREND_BUY/TREND_SELL/RANGE_BUY/RANGE_SELL
                    "TradeType",        // Buy/Sell
                    "BotRegime",        // Current regime state
                    "RegimeWouldBlock", // True if regime gate would have blocked
                    "VCEDecision",      // ALLOW/BLOCK/REVIEW
                    "VCEConfidence",    // 0.0-1.0
                    "VCEBlockReasons",  // Pipe-separated reasons
                    "VCEAllowReasons",  // Pipe-separated reasons
                    "TrendScore",       // 0.0-1.0
                    "ADX",              // ADX value
                    "ATR",              // ATR in pips
                    "EnvWidth",         // Envelope width in pips
                    "EnvAtrRatio",      // Envelope/ATR ratio
                    "RSI",              // RSI value
                    "DiPlus",           // DI+ value
                    "DiMinus",          // DI- value
                    "EntryPrice",       // Entry price
                    "SLPrice",          // Stop loss price
                    "PositionId",       // (CLOSE only) Position ID
                    "ActualResult",     // (CLOSE only) WIN/LOSS/BE
                    "NetProfit",        // (CLOSE only) $ profit
                    "Pips",             // (CLOSE only) Pips gained/lost
                    "ExitReason",       // (CLOSE only) SL/TP/BE/TimeStop/etc
                    "BarsHeld",         // (CLOSE only) Duration in bars
                    "MFE",              // (CLOSE only) Max favorable pips
                    "MAE"               // (CLOSE only) Max adverse pips
                ));
                
                Print($"[v30] Combined log initialized: {logPath}");
            }
            catch (Exception ex)
            {
                Print($"[v30] Failed to initialize combined log: {ex.Message}");
            }
        }

        /// <summary>
        /// v30: Generate next unique EvalId
        /// </summary>
        private long NextEvalId()
        {
            return System.Threading.Interlocked.Increment(ref _nextEvalId);
        }

        /// <summary>
        /// v30: Log EVAL row when entry is evaluated (before trade execution)
        /// </summary>
        private void LogV30EvalRow(long evalId, int index, string signalTag, TradeType tradeType,
                                   bool regimeWouldBlock, VCEAnalysisResult vceResult,
                                   double entryPrice, double slPrice)
        {
            if (_v30CombinedLogWriter == null) return;
            
            try
            {
                double atrPips = (atr != null && index < atr.Result.Count) ? atr.Result[index] / Symbol.PipSize : 0;
                double adxVal = (adx != null && index < adx.ADX.Count) ? adx.ADX[index] : 0;
                double rsiVal = (rsi != null && index < rsi.Result.Count) ? rsi.Result[index] : 0;
                double diPlus = (adx != null && index < adx.DIPlus.Count) ? adx.DIPlus[index] : 0;
                double diMinus = (adx != null && index < adx.DIMinus.Count) ? adx.DIMinus[index] : 0;
                double upperVal = (index < upperArray.Length) ? upperArray[index] : 0;
                double lowerVal = (index < lowerArray.Length) ? lowerArray[index] : 0;
                double envWidth = (upperVal - lowerVal) / Symbol.PipSize;
                double envAtrRatio = (atrPips > 0) ? envWidth / atrPips : 0;
                double trendScore = TrendScore();
                
                string blockReasons = vceResult != null ? string.Join("|", vceResult.BlockReasons) : "";
                string allowReasons = vceResult != null ? string.Join("|", vceResult.AllowReasons) : "";
                string vceDecision = vceResult != null ? vceResult.Decision.ToString() : "";
                double vceConfidence = vceResult != null ? vceResult.Confidence : 0;
                
                lock (_v30LogLock)
                {
                    _v30CombinedLogWriter.WriteLine(string.Join(",",
                        "EVAL",
                        evalId,
                        Server.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                        index,
                        signalTag,
                        tradeType,
                        currentRegime,
                        regimeWouldBlock,
                        vceDecision,
                        vceConfidence.ToString("F3"),
                        $"\"{blockReasons}\"",
                        $"\"{allowReasons}\"",
                        trendScore.ToString("F3"),
                        adxVal.ToString("F1"),
                        atrPips.ToString("F2"),
                        envWidth.ToString("F2"),
                        envAtrRatio.ToString("F3"),
                        rsiVal.ToString("F1"),
                        diPlus.ToString("F1"),
                        diMinus.ToString("F1"),
                        entryPrice.ToString("F5"),
                        slPrice.ToString("F5"),
                        "", "", "", "", "", "", "", ""  // CLOSE-only fields empty
                    ));
                    _v30CombinedLogWriter.Flush();
                }
                
                // Store for linking when position closes
                _evalIdRegimeWouldBlock[evalId] = regimeWouldBlock;
            }
            catch (Exception ex)
            {
                Print($"[v30] LogEvalRow error: {ex.Message}");
            }
        }

        /// <summary>
        /// v30: Log CLOSE row when trade closes (links to EVAL via EvalId)
        /// </summary>
        private void LogV30CloseRow(long positionId, long evalId, string signalTag,
                                    TradeType tradeType, string actualResult,
                                    double netProfit, double pips, string exitReason,
                                    int barsHeld, double mfe, double mae)
        {
            if (_v30CombinedLogWriter == null) return;
            
            try
            {
                bool regimeWouldBlock = _evalIdRegimeWouldBlock.ContainsKey(evalId) && _evalIdRegimeWouldBlock[evalId];
                
                lock (_v30LogLock)
                {
                    _v30CombinedLogWriter.WriteLine(string.Join(",",
                        "CLOSE",
                        evalId,
                        Server.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                        "", "", // BarIndex, SignalTag already in EVAL
                        tradeType,
                        "", // BotRegime (from EVAL)
                        regimeWouldBlock,
                        "", "", "", "",  // VCE fields (from EVAL)
                        "", "", "", "", "", "", "", "", // Numeric fields (from EVAL)
                        "", "",
                        positionId,
                        actualResult,
                        netProfit.ToString("F2"),
                        pips.ToString("F1"),
                        $"\"{exitReason}\"",
                        barsHeld,
                        mfe.ToString("F1"),
                        mae.ToString("F1")
                    ));
                    _v30CombinedLogWriter.Flush();
                }
                
                // Cleanup mappings
                if (_evalIdRegimeWouldBlock.ContainsKey(evalId))
                    _evalIdRegimeWouldBlock.Remove(evalId);
            }
            catch (Exception ex)
            {
                Print($"[v30] LogCloseRow error: {ex.Message}");
            }
        }

        /// <summary>
        /// v30: Cleanup combined log resources
        /// </summary>
        private void CleanupV30CombinedLog()
        {
            if (_v30CombinedLogWriter != null)
            {
                try
                {
                    _v30CombinedLogWriter.Flush();
                    _v30CombinedLogWriter.Close();
                    _v30CombinedLogWriter.Dispose();
                }
                catch { }
                _v30CombinedLogWriter = null;
            }
        }

        /// <summary>
        /// v30: Check if regime would block this trade (without actually blocking in LogOnly mode)
        /// Returns true if regime gate would block this trade
        /// </summary>
        private bool V30CheckRegimeWouldBlock(TradeType tradeType)
        {
            // In FILTER mode or OFF mode, this returns false (we don't need to track "would block")
            if (RegimeGateMode == RegimeGateModeEnum.Off || RegimeGateMode == RegimeGateModeEnum.Filter)
                return false;
            
            // Check if current regime would normally block this trade direction
            if (tradeType == TradeType.Buy)
            {
                // Buy trades blocked in TrendDown regime
                if (currentRegime == RegimeStateEnum.TrendDown)
                    return true;
            }
            else
            {
                // Sell trades blocked in TrendUp regime
                if (currentRegime == RegimeStateEnum.TrendUp)
                    return true;
            }
            
            // Transition and HighVol block both directions
            if (currentRegime == RegimeStateEnum.Transition || currentRegime == RegimeStateEnum.HighVol)
                return true;
            
            return false;
        }

        /// <summary>
        /// v30: Get effective TrendScoreMin (uses v30 relaxed value if enabled)
        /// </summary>
        private double GetEffectiveTrendScoreMin()
        {
            return UseV30RelaxedFilters ? V30TrendScoreMin : TrendScoreMin;
        }

        /// <summary>
        /// v30: Get effective MinAdx (uses v30 relaxed value if enabled)
        /// </summary>
        private double GetEffectiveMinAdx()
        {
            return UseV30RelaxedFilters ? V30MinAdx : MinAdx;
        }

        /// <summary>
        /// v30: Get effective MinEnvWidthAtrRatio (uses v30 relaxed value if enabled)
        /// </summary>
        private double GetEffectiveMinEnvWidthAtrRatio()
        {
            return UseV30RelaxedFilters ? V30MinEnvWidthAtrRatio : MinEnvWidthAtrRatio;
        }

        /// <summary>
        /// v30: Get effective DiDeltaMin (uses v30 relaxed value if enabled)
        /// </summary>
        private double GetEffectiveDiDeltaMin()
        {
            return UseV30RelaxedFilters ? V30DiDeltaMin : DiDeltaMin;
        }

        #endregion

        #region v29 Vision Confirmation Engine (VCE)

        /// <summary>
        /// Initialize VCE logging - creates log folder and CSV file for VCE analysis results
        /// Also initializes OpenAI Vision API client if enabled
        /// </summary>
        private void InitializeVCELogging()
        {
            if (VCEMode == VCEModeEnum.Off)
                return;
                
            try
            {
                Directory.CreateDirectory(VCELogFolder);
                var vceLogPath = Path.Combine(VCELogFolder, $"vce_log_{RunTag}_{runStartWallClockUtc:yyyyMMdd_HHmmss}.csv");
                _vceLogWriter = new StreamWriter(vceLogPath, true, Encoding.UTF8);
                _vceLogWriter.WriteLine("Time,BarIndex,TradeType,BotRegime,VCERegime,Decision,Confidence,BlockReasons,AllowReasons,RiskFlags,Notes,AnalysisTimeMs,WouldBlock,ActualResult,VisionAPI");
                Print($"[v29 VCE] Logging initialized: {vceLogPath}");
                
                // Initialize OpenAI Vision API client if enabled
                if (VCEUseVisionAPI && !string.IsNullOrEmpty(OpenAiApiKey))
                {
                    _vceHttpClient = new HttpClient();
                    _vceHttpClient.Timeout = TimeSpan.FromSeconds(VisionApiTimeoutSec);
                    _vceHttpClient.DefaultRequestHeaders.Authorization = 
                        new AuthenticationHeaderValue("Bearer", OpenAiApiKey);
                    _vceHttpClient.DefaultRequestHeaders.Accept.Add(
                        new MediaTypeWithQualityHeaderValue("application/json"));
                    _vceVisionApiAvailable = true;
                    Print($"[v29 VCE] OpenAI Vision API initialized (Model: {OpenAiModel})");
                }
                else if (VCEUseVisionAPI)
                {
                    Print("[v29 VCE] WARNING: Vision API enabled but no API key provided - using heuristics only");
                }
            }
            catch (Exception ex)
            {
                Print($"[v29 VCE] Failed to initialize logging: {ex.Message}");
            }
        }

        /// <summary>
        /// Main VCE analysis function - analyzes chart context for whipsaw risk
        /// Currently implements a heuristic-based analysis (stub for future OpenAI Vision integration)
        /// </summary>
        private VCEAnalysisResult AnalyzeEntryWithVCE(int index, TradeType tradeType, double smoothed, double upperVal, double lowerVal)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var result = new VCEAnalysisResult();
            
            // Default to ALLOW (VCE is conservative veto-only)
            result.Decision = VCEDecisionEnum.Allow;
            result.Confidence = 0.5;
            result.DetectedRegime = currentRegime.ToString();
            
            try
            {
                // ========== HEURISTIC ANALYSIS (stub for future Vision API) ==========
                // These are pattern-based checks that approximate what Vision analysis would detect
                
                double atrVal = (atr != null && index < atr.Result.Count) ? atr.Result[index] : 0;
                double atrPips = atrVal / Symbol.PipSize;
                double adxVal = (adx != null && index < adx.ADX.Count) ? adx.ADX[index] : 0;
                double envWidth = (upperVal - lowerVal) / Symbol.PipSize;
                double trendScore = TrendScore();
                
                // 1. VOLATILE CHOP DETECTION
                // If we're seeing rapid regime changes or ATR spike, flag as high risk
                bool atrSpike = false;
                if (atrSma != null && atrSma.Result.Count > 0 && atr.Result.LastValue > atrSma.Result.LastValue * 1.8)
                {
                    atrSpike = true;
                    result.RiskFlags["atr_spike"] = true;
                    result.BlockReasons.Add("ATR_SPIKE_VOLATILE");
                }
                
                // 2. WEAK TREND DETECTION
                // Low ADX + Low TrendScore = likely range/chop
                if (adxVal < 18 && trendScore < 0.5)
                {
                    result.RiskFlags["weak_trend"] = true;
                    result.BlockReasons.Add("WEAK_TREND_LOW_MOMENTUM");
                }
                
                // 3. ENVELOPE SQUEEZE DETECTION
                // Very tight envelope often precedes expansion in wrong direction
                double envAtrRatio = (atrVal > 0) ? envWidth / atrPips : 1.0;
                if (envAtrRatio < 0.15)
                {
                    result.RiskFlags["envelope_squeeze"] = true;
                    result.BlockReasons.Add("ENVELOPE_SQUEEZE_EXPANSION_RISK");
                }
                
                // 4. CONFLICTING SIGNALS DETECTION
                // Check if recent bars show indecision (doji patterns, inside bars)
                bool indecision = false;
                if (index >= 2)
                {
                    double bar1Range = Math.Abs(workingBars.HighPrices[index] - workingBars.LowPrices[index]);
                    double bar1Body = Math.Abs(workingBars.OpenPrices[index] - workingBars.ClosePrices[index]);
                    if (bar1Body < bar1Range * 0.25) // Doji-like
                    {
                        indecision = true;
                        result.RiskFlags["doji_indecision"] = true;
                    }
                }
                
                // 5. REVERSAL CANDLE DETECTION
                // Large wick in trade direction = potential reversal
                bool reversalWick = false;
                if (index >= 1)
                {
                    double high = workingBars.HighPrices[index];
                    double low = workingBars.LowPrices[index];
                    double close = workingBars.ClosePrices[index];
                    double open = workingBars.OpenPrices[index];
                    double range = high - low;
                    
                    if (tradeType == TradeType.Buy)
                    {
                        // For buy, upper wick > 60% of range = bearish rejection
                        double upperWick = high - Math.Max(open, close);
                        if (range > 0 && upperWick / range > 0.6)
                        {
                            reversalWick = true;
                            result.RiskFlags["bearish_rejection"] = true;
                            result.BlockReasons.Add("BEARISH_REJECTION_WICK");
                        }
                    }
                    else
                    {
                        // For sell, lower wick > 60% of range = bullish rejection
                        double lowerWick = Math.Min(open, close) - low;
                        if (range > 0 && lowerWick / range > 0.6)
                        {
                            reversalWick = true;
                            result.RiskFlags["bullish_rejection"] = true;
                            result.BlockReasons.Add("BULLISH_REJECTION_WICK");
                        }
                    }
                }
                
                // 6. CHOP ZONE DETECTION (from v25 chop lock)
                if (IsChopLocked())
                {
                    result.RiskFlags["chop_locked"] = true;
                    result.BlockReasons.Add("CHOP_ZONE_ACTIVE");
                }
                
                // ========== ALLOW REASONS (positive signals) ==========
                if (trendScore >= 0.7)
                    result.AllowReasons.Add($"STRONG_TREND_SCORE_{trendScore:F2}");
                    
                if (adxVal >= 25)
                    result.AllowReasons.Add($"STRONG_ADX_{adxVal:F1}");
                    
                if (envAtrRatio >= 0.5 && envAtrRatio <= 1.5)
                    result.AllowReasons.Add("HEALTHY_ENVELOPE_WIDTH");
                
                // ========== DECISION LOGIC ==========
                int blockCount = result.BlockReasons.Count;
                int allowCount = result.AllowReasons.Count;
                
                // Calculate confidence based on signal clarity
                if (blockCount == 0 && allowCount >= 2)
                {
                    result.Decision = VCEDecisionEnum.Allow;
                    result.Confidence = 0.8 + (allowCount * 0.05);
                }
                else if (blockCount >= 2 && atrSpike)
                {
                    result.Decision = VCEDecisionEnum.Block;
                    result.Confidence = 0.7 + (blockCount * 0.05);
                }
                else if (blockCount >= 3)
                {
                    result.Decision = VCEDecisionEnum.Block;
                    result.Confidence = 0.65 + (blockCount * 0.05);
                }
                else if (blockCount >= 1 && allowCount == 0)
                {
                    result.Decision = VCEDecisionEnum.NeedHumanReview;
                    result.Confidence = 0.5;
                }
                else
                {
                    result.Decision = VCEDecisionEnum.Allow;
                    result.Confidence = 0.6;
                }
                
                // Cap confidence
                result.Confidence = Math.Min(result.Confidence, 0.95);
                
                result.Notes = $"Blocks:{blockCount} Allows:{allowCount} TrendScore:{trendScore:F2} ADX:{adxVal:F1}";
                
                // ========== VISION API ENHANCEMENT (GPT-5.2) ==========
                // If Vision API is enabled and available, enhance heuristic result with AI analysis
                if (VCEUseVisionAPI && _vceVisionApiAvailable)
                {
                    var visionResult = AnalyzeWithVisionAPI(index, tradeType, result);
                    stopwatch.Stop();
                    visionResult.AnalysisTimeMs = stopwatch.ElapsedMilliseconds;
                    return visionResult;
                }
            }
            catch (Exception ex)
            {
                result.Decision = VCEDecisionEnum.Allow; // Fail-safe: don't block on errors
                result.Notes = $"Error: {ex.Message}";
            }
            
            stopwatch.Stop();
            result.AnalysisTimeMs = stopwatch.ElapsedMilliseconds;
            
            return result;
        }

        /// <summary>
        /// Calls OpenAI GPT-5.2 Vision API to analyze chart for whipsaw risk
        /// Returns enhanced VCE result with Vision AI insights
        /// </summary>
        private VCEAnalysisResult AnalyzeWithVisionAPI(int index, TradeType tradeType, VCEAnalysisResult heuristicResult)
        {
            if (!_vceVisionApiAvailable || _vceHttpClient == null)
                return heuristicResult;
                
            try
            {
                // Capture chart screenshot - will be null during CLI backtesting
                byte[] chartshot = null;
                try { chartshot = Chart.TakeChartshot(); } catch { }
                
                // If no live chart available (backtesting), generate synthetic candlestick chart
                if (chartshot == null || chartshot.Length == 0)
                {
                    chartshot = GenerateSyntheticCandlestickChart(index, 50); // Last 50 bars
                    if (chartshot == null || chartshot.Length == 0)
                    {
                        heuristicResult.Notes += " | Vision: Chart gen failed";
                        return heuristicResult;
                    }
                    heuristicResult.Notes += " | SyntheticChart";
                }
                
                string base64Image = Convert.ToBase64String(chartshot);
                
                // Construct prompt for whipsaw detection
                string systemPrompt = @"You are a market-structure classifier for trading whipsaw risk detection. 
Analyze the chart image and the proposed trade to determine if it's likely to immediately reverse (whipsaw).

Respond ONLY with a JSON object in this exact format:
{
  ""decision"": ""ALLOW"" or ""BLOCK"" or ""REVIEW"",
  ""confidence"": 0.0 to 1.0,
  ""regime"": ""TREND_UP"" or ""TREND_DOWN"" or ""RANGE"" or ""VOLATILE"",
  ""whipsaw_risk"": ""LOW"" or ""MEDIUM"" or ""HIGH"",
  ""block_reasons"": [""reason1"", ""reason2""],
  ""allow_reasons"": [""reason1"", ""reason2""],
  ""key_observation"": ""one sentence summary""
}";

                string userPrompt = $@"Analyze this {Symbol.Name} {TimeFrame.Name} chart.
Proposed trade: {tradeType} (direction: {(tradeType == TradeType.Buy ? "LONG" : "SHORT")})
Bot's current regime: {currentRegime}
Heuristic flags: {string.Join(", ", heuristicResult.BlockReasons)}

Should this entry be ALLOWED or BLOCKED due to whipsaw risk?";

                // Build request body using Dictionary for JSON serialization
                var messages = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        { "role", "system" },
                        { "content", systemPrompt }
                    },
                    new Dictionary<string, object>
                    {
                        { "role", "user" },
                        { "content", new List<object>
                            {
                                new Dictionary<string, object> { { "type", "text" }, { "text", userPrompt } },
                                new Dictionary<string, object> 
                                { 
                                    { "type", "image_url" }, 
                                    { "image_url", new Dictionary<string, string> { { "url", $"data:image/png;base64,{base64Image}" } } }
                                }
                            }
                        }
                    }
                };

                // GPT-5.2 requires 'max_completion_tokens' instead of 'max_tokens'
                // Older models (GPT-4o, GPT-4.1) use 'max_tokens'
                bool isGpt5Series = OpenAiModel.StartsWith("gpt-5");
                string tokenParamName = isGpt5Series ? "max_completion_tokens" : "max_tokens";
                
                var requestBody = new Dictionary<string, object>
                {
                    { "model", OpenAiModel },
                    { "messages", messages },
                    { tokenParamName, 500 },
                    { "temperature", 0.2 }
                };
                
                // Note: GPT-5.2 uses different parameter name for token limits
                // - GPT-5 series: max_completion_tokens
                // - GPT-4 series: max_tokens
                
                string jsonBody = JsonSerializer.Serialize(requestBody);
                var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                
                Print($"[VCE] Calling Vision API: {OpenAiModel} for {tradeType} trade at bar {index}");
                
                // Make API call synchronously (cAlgo doesn't support async well in OnBar)
                var response = _vceHttpClient.PostAsync("https://api.openai.com/v1/chat/completions", content).Result;
                
                if (!response.IsSuccessStatusCode)
                {
                    string errorBody = response.Content.ReadAsStringAsync().Result;
                    Print($"[VCE] Vision API error: {response.StatusCode} - {errorBody}");
                    heuristicResult.Notes += $" | Vision API error: {response.StatusCode}";
                    return heuristicResult;
                }
                
                string responseJson = response.Content.ReadAsStringAsync().Result;
                Print($"[VCE] Vision API response received successfully");
                
                // Parse response
                using (JsonDocument doc = JsonDocument.Parse(responseJson))
                {
                    var root = doc.RootElement;
                    var choices = root.GetProperty("choices");
                    if (choices.GetArrayLength() > 0)
                    {
                        var messageContent = choices[0].GetProperty("message").GetProperty("content").GetString();
                        
                        Print($"[VCE] Vision analysis: {messageContent.Substring(0, Math.Min(200, messageContent.Length))}...");
                        
                        // Parse the AI's JSON response
                        var visionResult = ParseVisionResponse(messageContent, heuristicResult);
                        visionResult.Notes += $" | VisionAPI:{OpenAiModel}";
                        Print($"[VCE] Decision: {visionResult.Decision} (confidence: {visionResult.Confidence:F2})");
                        return visionResult;
                    }
                }
            }
            catch (AggregateException ae)
            {
                var innerMsg = ae.InnerException?.Message ?? ae.Message;
                heuristicResult.Notes += $" | Vision timeout/error: {innerMsg}";
            }
            catch (Exception ex)
            {
                heuristicResult.Notes += $" | Vision error: {ex.Message}";
            }
            
            return heuristicResult;
        }

        /// <summary>
        /// Parse GPT-4o Vision API JSON response into VCEAnalysisResult
        /// </summary>
        private VCEAnalysisResult ParseVisionResponse(string jsonContent, VCEAnalysisResult fallback)
        {
            try
            {
                // Clean up potential markdown formatting
                string cleanJson = jsonContent.Trim();
                if (cleanJson.StartsWith("```json"))
                    cleanJson = cleanJson.Substring(7);
                if (cleanJson.StartsWith("```"))
                    cleanJson = cleanJson.Substring(3);
                if (cleanJson.EndsWith("```"))
                    cleanJson = cleanJson.Substring(0, cleanJson.Length - 3);
                cleanJson = cleanJson.Trim();
                
                using (JsonDocument doc = JsonDocument.Parse(cleanJson))
                {
                    var root = doc.RootElement;
                    var result = new VCEAnalysisResult();
                    
                    // Parse decision
                    string decision = root.TryGetProperty("decision", out var decProp) 
                        ? decProp.GetString()?.ToUpperInvariant() ?? "ALLOW" 
                        : "ALLOW";
                    result.Decision = decision switch
                    {
                        "BLOCK" => VCEDecisionEnum.Block,
                        "REVIEW" => VCEDecisionEnum.NeedHumanReview,
                        _ => VCEDecisionEnum.Allow
                    };
                    
                    // Parse confidence
                    result.Confidence = root.TryGetProperty("confidence", out var confProp) 
                        ? confProp.GetDouble() 
                        : 0.5;
                    
                    // Parse regime
                    result.DetectedRegime = root.TryGetProperty("regime", out var regProp) 
                        ? regProp.GetString() ?? fallback.DetectedRegime 
                        : fallback.DetectedRegime;
                    
                    // Parse block reasons
                    if (root.TryGetProperty("block_reasons", out var blockProp) && blockProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var reason in blockProp.EnumerateArray())
                        {
                            var r = reason.GetString();
                            if (!string.IsNullOrEmpty(r))
                                result.BlockReasons.Add($"VISION:{r}");
                        }
                    }
                    
                    // Parse allow reasons
                    if (root.TryGetProperty("allow_reasons", out var allowProp) && allowProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var reason in allowProp.EnumerateArray())
                        {
                            var r = reason.GetString();
                            if (!string.IsNullOrEmpty(r))
                                result.AllowReasons.Add($"VISION:{r}");
                        }
                    }
                    
                    // Parse whipsaw risk as a risk flag
                    if (root.TryGetProperty("whipsaw_risk", out var riskProp))
                    {
                        string risk = riskProp.GetString() ?? "MEDIUM";
                        result.RiskFlags[$"vision_whipsaw_{risk.ToLowerInvariant()}"] = true;
                    }
                    
                    // Parse key observation
                    string observation = root.TryGetProperty("key_observation", out var obsProp) 
                        ? obsProp.GetString() ?? "" 
                        : "";
                    result.Notes = $"Vision: {observation}";
                    
                    // Merge with heuristic results (combine block/allow reasons)
                    foreach (var br in fallback.BlockReasons)
                        if (!result.BlockReasons.Contains(br))
                            result.BlockReasons.Add($"HEUR:{br}");
                    foreach (var ar in fallback.AllowReasons)
                        if (!result.AllowReasons.Contains(ar))
                            result.AllowReasons.Add($"HEUR:{ar}");
                    foreach (var rf in fallback.RiskFlags)
                        if (!result.RiskFlags.ContainsKey(rf.Key))
                            result.RiskFlags[rf.Key] = rf.Value;
                    
                    result.AnalysisTimeMs = fallback.AnalysisTimeMs;
                    
                    return result;
                }
            }
            catch (Exception ex)
            {
                fallback.Notes += $" | Vision parse error: {ex.Message}";
                return fallback;
            }
        }

        /// <summary>
        /// Generates a synthetic candlestick chart image from bar data for Vision API analysis during backtesting.
        /// Uses System.Drawing to render OHLC candles with envelope bands and EMA.
        /// </summary>
        private byte[] GenerateSyntheticCandlestickChart(int currentIndex, int barsToShow = 50)
        {
            try
            {
                int startIdx = Math.Max(0, currentIndex - barsToShow + 1);
                int actualBars = currentIndex - startIdx + 1;
                if (actualBars < 5) return null;
                
                // Chart dimensions
                int width = 800;
                int height = 600;
                int marginLeft = 60;
                int marginRight = 20;
                int marginTop = 40;
                int marginBottom = 60;
                int chartWidth = width - marginLeft - marginRight;
                int chartHeight = height - marginTop - marginBottom;
                
                // Find price range
                double minPrice = double.MaxValue;
                double maxPrice = double.MinValue;
                for (int i = startIdx; i <= currentIndex; i++)
                {
                    minPrice = Math.Min(minPrice, workingBars.LowPrices[i]);
                    maxPrice = Math.Max(maxPrice, workingBars.HighPrices[i]);
                }
                double priceRange = maxPrice - minPrice;
                if (priceRange < 0.0001) priceRange = 1; // Prevent division by zero
                
                // Add padding to price range
                minPrice -= priceRange * 0.05;
                maxPrice += priceRange * 0.05;
                priceRange = maxPrice - minPrice;
                
                // Helper function to convert price to Y coordinate
                Func<double, int> priceToY = (price) => 
                    marginTop + (int)((maxPrice - price) / priceRange * chartHeight);
                
                // Calculate candle width
                int candleWidth = Math.Max(2, (chartWidth / actualBars) - 2);
                int candleSpacing = chartWidth / actualBars;
                
                using (SysDrawing.Bitmap bitmap = new SysDrawing.Bitmap(width, height))
                using (SysDrawing.Graphics g = SysDrawing.Graphics.FromImage(bitmap))
                {
                    // Background
                    g.Clear(SysDrawing.Color.FromArgb(30, 30, 40)); // Dark background
                    
                    // Draw grid lines
                    using (SysDrawing.Pen gridPen = new SysDrawing.Pen(SysDrawing.Color.FromArgb(50, 50, 60), 1))
                    {
                        for (int i = 0; i <= 5; i++)
                        {
                            int y = marginTop + (chartHeight * i / 5);
                            g.DrawLine(gridPen, marginLeft, y, width - marginRight, y);
                        }
                    }
                    
                    // Draw envelope bands if available
                    if (upperArray != null && lowerArray != null)
                    {
                        using (SysDrawing.Pen upperPen = new SysDrawing.Pen(SysDrawing.Color.FromArgb(100, 255, 100, 100), 2))
                        using (SysDrawing.Pen lowerPen = new SysDrawing.Pen(SysDrawing.Color.FromArgb(100, 100, 255, 100), 2))
                        {
                            for (int i = startIdx; i < currentIndex; i++)
                            {
                                int x1 = marginLeft + ((i - startIdx) * candleSpacing) + candleSpacing / 2;
                                int x2 = marginLeft + ((i - startIdx + 1) * candleSpacing) + candleSpacing / 2;
                                
                                if (i < upperArray.Length && i + 1 < upperArray.Length)
                                {
                                    g.DrawLine(upperPen, x1, priceToY(upperArray[i]), x2, priceToY(upperArray[i + 1]));
                                    g.DrawLine(lowerPen, x1, priceToY(lowerArray[i]), x2, priceToY(lowerArray[i + 1]));
                                }
                            }
                        }
                    }
                    
                    // Draw EMA if available
                    if (ema != null && ema.Result.Count > currentIndex)
                    {
                        using (SysDrawing.Pen emaPen = new SysDrawing.Pen(SysDrawing.Color.FromArgb(200, 255, 215, 0), 2)) // Gold
                        {
                            for (int i = startIdx; i < currentIndex; i++)
                            {
                                int x1 = marginLeft + ((i - startIdx) * candleSpacing) + candleSpacing / 2;
                                int x2 = marginLeft + ((i - startIdx + 1) * candleSpacing) + candleSpacing / 2;
                                g.DrawLine(emaPen, x1, priceToY(ema.Result[i]), x2, priceToY(ema.Result[i + 1]));
                            }
                        }
                    }
                    
                    // Draw candlesticks
                    using (SysDrawing.Pen wickPen = new SysDrawing.Pen(SysDrawing.Color.White, 1))
                    using (SysDrawing.SolidBrush bullBrush = new SysDrawing.SolidBrush(SysDrawing.Color.FromArgb(0, 200, 100)))
                    using (SysDrawing.SolidBrush bearBrush = new SysDrawing.SolidBrush(SysDrawing.Color.FromArgb(220, 50, 50)))
                    {
                        for (int i = startIdx; i <= currentIndex; i++)
                        {
                            int x = marginLeft + ((i - startIdx) * candleSpacing) + candleSpacing / 2;
                            double open = workingBars.OpenPrices[i];
                            double high = workingBars.HighPrices[i];
                            double low = workingBars.LowPrices[i];
                            double close = workingBars.ClosePrices[i];
                            
                            bool bullish = close >= open;
                            int yOpen = priceToY(open);
                            int yClose = priceToY(close);
                            int yHigh = priceToY(high);
                            int yLow = priceToY(low);
                            
                            // Draw wick
                            g.DrawLine(wickPen, x, yHigh, x, yLow);
                            
                            // Draw body
                            int bodyTop = Math.Min(yOpen, yClose);
                            int bodyHeight = Math.Max(1, Math.Abs(yOpen - yClose));
                            SysDrawing.Rectangle body = new SysDrawing.Rectangle(x - candleWidth / 2, bodyTop, candleWidth, bodyHeight);
                            g.FillRectangle(bullish ? bullBrush : bearBrush, body);
                            
                            // Highlight current bar
                            if (i == currentIndex)
                            {
                                using (SysDrawing.Pen highlightPen = new SysDrawing.Pen(SysDrawing.Color.Yellow, 2))
                                {
                                    g.DrawRectangle(highlightPen, body.X - 2, body.Y - 2, body.Width + 4, body.Height + 4);
                                }
                            }
                        }
                    }
                    
                    // Draw title and info
                    using (SysDrawing.Font titleFont = new SysDrawing.Font("Arial", 12, SysDrawing.FontStyle.Bold))
                    using (SysDrawing.Font infoFont = new SysDrawing.Font("Arial", 10))
                    using (SysDrawing.SolidBrush textBrush = new SysDrawing.SolidBrush(SysDrawing.Color.White))
                    {
                        g.DrawString($"{Symbol.Name} {TimeFrame.Name} - Regime: {currentRegime}", titleFont, textBrush, marginLeft, 10);
                        g.DrawString($"Bar {currentIndex} | Close: {workingBars.ClosePrices[currentIndex]:F2}", infoFont, textBrush, marginLeft, height - 25);
                    }
                    
                    // Draw price axis labels
                    using (SysDrawing.Font axisFont = new SysDrawing.Font("Arial", 8))
                    using (SysDrawing.SolidBrush axisBrush = new SysDrawing.SolidBrush(SysDrawing.Color.Gray))
                    {
                        for (int i = 0; i <= 5; i++)
                        {
                            int y = marginTop + (chartHeight * i / 5);
                            double price = maxPrice - (priceRange * i / 5);
                            g.DrawString(price.ToString("F2"), axisFont, axisBrush, 5, y - 6);
                        }
                    }
                    
                    // Convert to PNG bytes
                    using (MemoryStream ms = new MemoryStream())
                    {
                        bitmap.Save(ms, ImageFormat.Png);
                        return ms.ToArray();
                    }
                }
            }
            catch (Exception ex)
            {
                Print($"[v29 VCE] Chart generation error: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Check if VCE would block this entry
        /// Returns true if entry should be blocked
        /// </summary>
        private bool ShouldVCEBlockEntry(int index, TradeType tradeType, double smoothed, double upperVal, double lowerVal, out string blockReason)
        {
            blockReason = "";
            
            if (VCEMode == VCEModeEnum.Off)
                return false;
            
            var analysis = AnalyzeEntryWithVCE(index, tradeType, smoothed, upperVal, lowerVal);
            
            // Log the analysis
            LogVCEAnalysis(index, tradeType, analysis);
            
            // In LOG_ONLY mode, never actually block
            if (VCEMode == VCEModeEnum.LogOnly)
            {
                if (analysis.Decision == VCEDecisionEnum.Block && analysis.Confidence >= VCEMinConfidenceToBlock)
                {
                    Print($"[v29 VCE LOG_ONLY] Would have BLOCKED: {string.Join(",", analysis.BlockReasons)} (conf:{analysis.Confidence:F2})");
                }
                return false;
            }
            
            // LIVE_GATE mode: actually block if conditions met
            if (VCEMode == VCEModeEnum.LiveGate)
            {
                if (analysis.Decision == VCEDecisionEnum.Block && analysis.Confidence >= VCEMinConfidenceToBlock)
                {
                    blockReason = $"VCE_BLOCK:{string.Join(",", analysis.BlockReasons)}";
                    Print($"[v29 VCE BLOCKED] {blockReason} (conf:{analysis.Confidence:F2})");
                    return true;
                }
            }
            
            return false;
        }

        /// <summary>
        /// Log VCE analysis results to CSV
        /// </summary>
        private void LogVCEAnalysis(int index, TradeType tradeType, VCEAnalysisResult analysis)
        {
            if (_vceLogWriter == null)
                return;
                
            try
            {
                lock (_vceLogLock)
                {
                    string blockReasons = string.Join("|", analysis.BlockReasons);
                    string allowReasons = string.Join("|", analysis.AllowReasons);
                    string riskFlags = string.Join("|", analysis.RiskFlags.Where(kv => kv.Value).Select(kv => kv.Key));
                    bool wouldBlock = analysis.Decision == VCEDecisionEnum.Block && analysis.Confidence >= VCEMinConfidenceToBlock;
                    
                    _vceLogWriter.WriteLine($"{Server.Time:yyyy-MM-dd HH:mm:ss},{index},{tradeType},{currentRegime},{analysis.DetectedRegime},{analysis.Decision},{analysis.Confidence:F3},{blockReasons},{allowReasons},{riskFlags},{analysis.Notes},{analysis.AnalysisTimeMs},{wouldBlock},");
                    _vceLogWriter.Flush();
                }
            }
            catch { }
        }

        /// <summary>
        /// v29 Improved Position Sizing - uses regime-aware multipliers and signal quality
        /// </summary>
        private double CalculateV29PositionSize(double stopPips)
        {
            double baseLots = V29BaseLotSize;
            
            // Apply regime multiplier
            double regimeMultiplier = 1.0;
            switch (currentRegime)
            {
                case RegimeStateEnum.TrendUp:
                case RegimeStateEnum.TrendDown:
                    regimeMultiplier = V29TrendSizeMultiplier;
                    break;
                case RegimeStateEnum.Range:
                    regimeMultiplier = V29RangeSizeMultiplier;
                    break;
                case RegimeStateEnum.Transition:
                    regimeMultiplier = 0.5; // Conservative in transition
                    break;
                case RegimeStateEnum.HighVol:
                    regimeMultiplier = 0.25; // Very conservative in high vol
                    break;
            }
            
            // Apply high-quality signal bonus
            double qualityMultiplier = 1.0;
            double ts = TrendScore();
            if (ts >= V29HighQualityTrendScoreMin)
            {
                qualityMultiplier = V29HighQualityMultiplier;
            }
            
            double lots = baseLots * regimeMultiplier * qualityMultiplier;
            
            // Risk cap: ensure we don't exceed max equity risk
            if (stopPips > 0)
            {
                double pipValuePerLot = Symbol.PipValue;
                double maxRiskMoney = Account.Equity * (V29MaxEquityRiskPct / 100.0);
                double maxLotsForRisk = maxRiskMoney / (stopPips * pipValuePerLot);
                lots = Math.Min(lots, maxLotsForRisk);
            }
            
            // Respect min/max bounds
            lots = Math.Max(lots, MinLots);
            lots = Math.Min(lots, MaxLots);
            
            Print($"[v29 Sizing] Base:{V29BaseLotSize:F2} x Regime:{regimeMultiplier:F2} x Quality:{qualityMultiplier:F2} = {lots:F3} lots");
            
            return lots;
        }

        /// <summary>
        /// Cleanup VCE resources on stop
        /// </summary>
        private void CleanupVCE()
        {
            if (_vceLogWriter != null)
            {
                try
                {
                    _vceLogWriter.Flush();
                    _vceLogWriter.Close();
                    _vceLogWriter.Dispose();
                }
                catch { }
                _vceLogWriter = null;
            }
            
            // Dispose HttpClient for Vision API
            if (_vceHttpClient != null)
            {
                try
                {
                    _vceHttpClient.Dispose();
                }
                catch { }
                _vceHttpClient = null;
                _vceVisionApiAvailable = false;
            }
        }

        #endregion
    }
}
