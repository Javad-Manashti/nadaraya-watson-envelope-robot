# NadarayaWatson Envelope Robot v30

> **A fully automated cTrader cBot** for algorithmic trading using Nadaraya-Watson kernel regression with multi-timeframe trend filtering, adaptive regime classification, and Fibonacci-based partial exits.

---

## Table of Contents

- [Overview](#overview)
- [How It Works](#how-it-works)
- [Architecture Diagram](#architecture-diagram)
- [Signal Workflow](#signal-workflow)
- [Features](#features)
- [Strategy Modes](#strategy-modes)
- [Parameters Reference](#parameters-reference)
- [Requirements](#requirements)
- [Installation](#installation)
- [Version History](#version-history)
- [License](#license)

---

## Overview

The **NadarayaWatson Envelope Robot** applies a non-parametric kernel regression technique — the **Nadaraya-Watson estimator** — to generate a smooth price curve and a dynamic envelope band around it. When price interacts with the envelope boundaries in alignment with an EMA cross signal and broader market regime, the bot enters a trade with a set of sub-orders distributed across Fibonacci extension levels.

Designed for use on cTrader 5.5+ running on demo or live accounts. Compatible with any broker on the cTrader platform.

---

## How It Works

### 1. Nadaraya-Watson Regression

The Nadaraya-Watson estimator computes a weighted average of past prices, where weights decay exponentially based on distance from the current bar (Gaussian kernel). This produces a non-parametric smooth curve — far more adaptive than a simple moving average.

$$
\hat{y}(x) = \frac{\sum_{i=1}^{n} K\left(\frac{x - x_i}{h}\right) y_i}{\sum_{i=1}^{n} K\left(\frac{x - x_i}{h}\right)}
$$

Where:
- $K$ = Gaussian kernel function
- $h$ = bandwidth (controls smoothness)
- $y_i$ = price values
- $x_i$ = bar indices

An **envelope** is then placed above and below this smooth curve using a configurable multiplier applied to the standard deviation of residuals.

### 2. EMA Cross Detection

A fast EMA monitors price crossovers against the Nadaraya-Watson smooth line. A cross from below signals a potential **buy zone**; a cross from above signals a potential **sell zone**. The bot tracks this cross for a configurable lookback window.

### 3. Regime Classification (v30)

Before entering a trade, the bot evaluates the current **market regime** using ADX, Directional Index (DI+ / DI-), and a composite trend score:

| Regime | Description |
|---|---|
| `TrendUp` | Strong upward directional movement |
| `TrendDown` | Strong downward directional movement |
| `Range` | Low ADX, price oscillating within a band |
| `Transition` | ADX rising but direction unclear |
| `HighVol` | Abnormal volatility spike detected |

The **Regime Gate** can be configured to block, log, or allow entries based on regime state.

### 4. Multi-Timeframe (HTF) Filter

Optionally, the bot checks a higher timeframe (auto-selected or manually specified) for EMA directional alignment. A trade is only entered if the HTF agrees with the working timeframe signal, reducing counter-trend entries.

### 5. Entry Filters

Before order placement, a configurable set of filters validates the entry quality:
- **Minimum envelope width** in pips
- **Maximum spread** guard
- **Minimum slope** of the smooth curve
- **RSI bounds** (avoid buying overbought / selling oversold)
- **Candle direction** match
- **Entry candle close proximity** to the envelope

### 6. Position Sizing

Position size is calculated adaptively based on:
- Base lot size
- Market regime multiplier (larger in trends, smaller in range)
- Signal quality multiplier (high-quality signals get larger allocation)
- Maximum equity risk percentage as a hard cap

### 7. Trade Execution — Fibonacci Sub-Orders

Each trade is split into up to **6 sub-orders**, each targeting a Fibonacci extension level as its Take Profit. When a level is hit, that sub-order closes with profit, reducing exposure while leaving remaining orders to run.

Default Fibonacci levels: `0.618 → 1.0 → 1.618 → 2.618 → 4.236 → 6.854`

Stop Loss is set dynamically using **ATR × Multiplier**, placing it beyond recent volatility.

### 8. Exit Strategy

Positions can be exited via three modes:

| Mode | Description |
|---|---|
| `EMACrossBack` | Exit all remaining sub-orders when EMA crosses back through smooth line |
| `PartialAtEnvelope` | Partial close when price returns to the envelope midline |
| `Both` | Combination of the above |

---

## Architecture Diagram

```
┌─────────────────────────────────────────────────────────────────┐
│                    NadarayaWatson Envelope Robot v30            │
└────────────────────────────┬────────────────────────────────────┘
                             │ New Bar Event
                             ▼
              ┌──────────────────────────┐
              │  Nadaraya-Watson Engine  │
              │  ┌──────────────────┐   │
              │  │  Kernel Regression│  │
              │  │  Smooth Curve     │  │
              │  │  Upper Envelope   │  │
              │  │  Lower Envelope   │  │
              │  └──────────────────┘   │
              └──────────┬───────────────┘
                         │
              ┌──────────▼───────────────┐
              │   HTF Filter (optional)  │
              │   Higher Timeframe EMA   │
              │   Direction Check        │
              └──────────┬───────────────┘
                    Pass │ Fail → Skip
                         │
              ┌──────────▼───────────────┐
              │   EMA Cross Detector     │
              │   Bull Cross → Long Zone │
              │   Bear Cross → Short Zone│
              └──────────┬───────────────┘
                   Found │ Not Found → Wait
                         │
              ┌──────────▼───────────────┐
              │   Regime Classifier      │
              │   ADX + DI+ DI-          │
              │   TrendScore Composite   │
              └──────────┬───────────────┘
                         │
              ┌──────────▼───────────────┐
              │   Regime Gate (v30)      │
              │   OFF / FILTER /         │
              │   LOG_ONLY / LOG+VCE     │
              └──────────┬───────────────┘
                    Pass │ Block → Veto / Log
                         │
              ┌──────────▼───────────────┐
              │   Entry Filters          │
              │   RSI / Spread / Width / │
              │   Slope / Candle Dir     │
              └──────────┬───────────────┘
                    Pass │ Fail → Skip
                         │
              ┌──────────▼───────────────┐
              │   Position Sizing        │
              │   Regime Multiplier      │
              │   Quality Multiplier     │
              │   Max Equity Risk Cap    │
              └──────────┬───────────────┘
                         │
              ┌──────────▼───────────────┐
              │   Order Placement        │
              │   6 Sub-orders           │
              │   ATR-based SL           │
              │   Fibonacci TP Levels    │
              └──────────┬───────────────┘
                         │
              ┌──────────▼───────────────┐
              │   Trade Management       │
              │   Partial Close at each  │
              │   Fibonacci hit          │
              │   EMA Crossback Exit     │
              └──────────────────────────┘
```

---

## Signal Workflow

```mermaid
flowchart TD
    A([New Bar]) --> B[Calculate NW Smooth\n& Envelope]
    B --> C{HTF Filter\nEnabled?}
    C -- Yes --> D{HTF EMA\nAligned?}
    C -- No --> E
    D -- Yes --> E[Detect EMA Cross\non Working TF]
    D -- No --> SKIP1([Skip — HTF Block])
    E --> F{Cross Found\nin Lookback?}
    F -- No --> WAIT([Wait for Signal])
    F -- Yes --> G[Classify Market\nRegime]
    G --> H{Regime Gate\nMode}
    H -- Filter/Block --> VETO([Veto Entry])
    H -- LogOnly --> I
    H -- Pass / Off --> I[Apply Entry Filters\nRSI · Spread · Width · Slope]
    I --> J{All Filters\nPass?}
    J -- No --> SKIP2([Skip Entry])
    J -- Yes --> K[Calculate ATR\nStop Loss]
    K --> L[Adaptive\nPosition Sizing]
    L --> M[Place 6 Sub-orders\nat Fibonacci TP Levels]
    M --> N{Price hits\nFib Level?}
    N -- Yes --> O[Partial Close\nSub-order]
    O --> N
    N -- EMA Crossback\nor Final TP --> P([Close All\nRemaining Orders])
```

---

## Features

| Feature | Description |
|---|---|
| **Nadaraya-Watson Kernel Regression** | Non-parametric smooth curve using Gaussian kernel with configurable bandwidth |
| **Dynamic Envelope** | Upper/lower bands derived from residual standard deviation with multiplier |
| **Multi-Timeframe Filter** | Auto or manual HTF EMA direction confirmation |
| **EMA Cross Detection** | Fast EMA crossover detection with configurable lookback |
| **3 Strategy Modes** | LegacyTouchEntry, CrossRetest, AdaptiveRegime |
| **Regime Classification** | ADX + DI composite scoring into 5 market states |
| **Regime Gate (v30)** | 4-mode gate — Off, Filter, LogOnly, LogPlusVCE |
| **Vision Confirmation Engine (v29)** | Optional OpenAI Vision API chart analysis to veto high-risk entries |
| **Fibonacci Partial Exits** | Up to 6 sub-orders with independent Fibonacci TP levels |
| **ATR Dynamic Stop Loss** | Stop placed at `ATR × Multiplier` from entry |
| **Adaptive Position Sizing** | Regime and signal quality multipliers with max equity risk cap |
| **Entry Filters** | RSI bounds, spread guard, slope check, envelope width, candle direction |
| **CSV Trade Logging** | Full trade and decision log in CSV format |
| **Visual Overlays** | Arrows, SL/TP lines, envelope, and signal labels on the chart |
| **Historical Signal Replay** | Backtest visualization of past signals directly on chart |

---

## Strategy Modes

### `LegacyTouchEntry`
Enters when price **touches** the envelope boundary after an EMA cross. Classic envelope-bounce approach. Best suited for ranging markets.

### `CrossRetest`
Waits for price to **cross the envelope, pull back, and retest** it from the other side before entering. Filters out false breakouts. More conservative.

### `AdaptiveRegime` *(default)*
Automatically selects entry logic based on the detected market regime:
- **Trend regime** → favors CrossRetest logic (momentum continuation)
- **Range regime** → favors LegacyTouchEntry (mean reversion)
- **Transition / HighVol** → applies additional filters or waits

---

## Parameters Reference

### Nadaraya-Watson
| Parameter | Default | Description |
|---|---|---|
| Bandwidth | `4` | Controls smoothness of the kernel regression curve. Higher = smoother |
| Multiplier (Envelope) | `1.5` | Envelope band width as a multiple of residual std dev |
| Slope Confirm Bars | `3` | Number of bars used to confirm curve slope direction |

### EMA
| Parameter | Default | Description |
|---|---|---|
| EMA Period | `4` | Period for the trend-tracking EMA |
| EMA Source | `Close` | Price source for EMA calculation |
| EMA Cross Lookback | `5` | How many bars back to search for a valid cross |

### Strategy
| Parameter | Default | Description |
|---|---|---|
| Strategy Mode | `AdaptiveRegime` | Entry mode: LegacyTouchEntry / CrossRetest / AdaptiveRegime |
| Cross Monitor Bars | `20` | Window to keep a cross signal active |
| Retest Requirement | `SmoothOnly` | What price must retest: smooth line, envelope, either, or both |

### Multi-Timeframe
| Parameter | Default | Description |
|---|---|---|
| Enable HTF Filter | `false` | Enable higher timeframe EMA alignment check |
| HTF Mode | `Auto` | Auto-select HTF based on working TF, or manual |
| Manual HTF | `H4` | Timeframe to use when HTF Mode is Manual |

### Trading
| Parameter | Default | Description |
|---|---|---|
| Total Order Amount (Lots) | `0.06` | Total lot size split across all sub-orders |
| TP/SL Ratio | `1.0` | Risk:reward target ratio |
| Use Dynamic SL (ATR) | `true` | Use ATR-based stop loss instead of fixed pips |
| ATR Period | `14` | ATR calculation period |
| ATR Multiplier | `1.5` | ATR multiplier for stop loss distance |

### Fibonacci Levels
| Parameter | Default | Description |
|---|---|---|
| Fib Level 1–6 | `0.618, 1.0, 1.618, 2.618, 4.236, 6.854` | TP extension levels for each sub-order |
| Number of Sub-Orders | `6` | How many sub-orders to distribute (3–6) |

### Exit Strategy
| Parameter | Default | Description |
|---|---|---|
| Exit Mode | `Both` | EMACrossBack, PartialAtEnvelope, or Both |

### v30 Regime Gate
| Parameter | Default | Description |
|---|---|---|
| Regime Gate Mode | `LogOnly` | Off / Filter / LogOnly / LogPlusVCE |
| Use v30 Relaxed Filters | `true` | Use relaxed thresholds for calibration |
| v30 TrendScore Min | `0.50` | Minimum composite trend score to enter |
| v30 Min ADX | `10.0` | Minimum ADX value required |
| v30 Min Env Width ATR Ratio | `0.15` | Envelope width must be ≥ this ratio of ATR |
| v30 DI Delta Min | `5.0` | Minimum DI+/DI- separation |

### Adaptive Position Sizing (v29)
| Parameter | Default | Description |
|---|---|---|
| Base Lot Size | `0.10` | Base lot size before multipliers |
| Trend Size Multiplier | `1.5` | Lot multiplier in trending regimes |
| Range Size Multiplier | `0.75` | Lot multiplier in ranging regimes |
| High Quality Signal Multiplier | `1.25` | Bonus multiplier for high-quality signals |
| Max Equity Risk Pct | `2.0` | Hard cap: max % of account equity at risk per trade |

---

## Requirements

- **cTrader** version 5.5 or later
- **.NET** (included with cTrader)
- A cTrader-compatible broker account (demo or live)
- *(Optional)* OpenAI API key — only required if Vision Confirmation Engine (`VCE`) is enabled

---

## Installation

1. **Clone or download** this repository.

2. **Open cTrader** and navigate to **Automate → New Robot**.

3. **Copy the contents** of `NadarayaWatsonEnvelopeRobot.cs` into the editor, or use **Add Existing File**.

4. Click **Build** to compile the robot.

5. **Attach the robot** to any chart:
   - Right-click the chart → **Attach Robot**
   - Select `NadarayaWatsonEnvelopeRobot`
   - Configure parameters as needed

6. *(Optional)* To run in **headless mode on Linux** using the cTrader console Docker image:
   ```bash
   docker run -d --name nadaraya-bot \
     -e CTRADER_CTID=your@email.com \
     -e CTRADER_PASSWORD=yourpassword \
     -e CTRADER_ACCOUNT=your_account_id \
     ghcr.io/spotware/ctrader-console:5.7.10 \
     start-bot NadarayaWatsonEnvelopeRobot
   ```

---

## Version History

| Version | Key Changes |
|---|---|
| **v30** | Regime Gate (Off/Filter/LogOnly/LogPlusVCE), combined evaluation+outcome log file, EvalId linkage for outcome tracking, relaxed default filters for calibration |
| **v29** | Vision Confirmation Engine (VCE) with optional OpenAI Vision API, adaptive position sizing with regime and quality multipliers, v29 entry confirmation filters |
| **v26** | RSI entry confirmation, candle direction filter, spread guard, envelope width minimum |
| **v1–v25** | Progressive development of core NW regression engine, EMA detection, HTF filter, Fibonacci exits |

---

## License

This project is released for educational and personal use. No warranty is provided. Use in live trading is at your own risk.

---

*Built for the [cTrader](https://ctrader.com) platform using the [cTrader Open API](https://help.ctrader.com/open-api/).*
