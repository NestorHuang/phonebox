# 台灣功能（NestorHuang/phonebox fork）

這些功能只在 fork 的 `tw-stocks` 分支上，全部由電腦上的 agent 處理。手機用的仍是上游簽章的 App，不需要重裝：資料透過手機原本就有的「Pushed value」小工具、通知和股票小工具顯示。

## 設定檔 `taiwan.json`

位置：`%APPDATA%\PhoneBox\taiwan.json`（和 `config.json` 同一個資料夾）。agent 第一次啟動時會寫入預設值。存檔後幾秒內生效，不必重新啟動。檔案格式錯誤時，agent 會沿用上一份正確的設定，並在 agent.log 留下警告。

```json
{
  "alerts": [
    { "code": "tw2330", "above": 1200, "below": 1000 },
    { "code": "usnvda", "changePct": 5 }
  ],
  "holdings": [
    { "code": "tw2330", "shares": 2000, "cost": 850.5 },
    { "code": "usaapl", "shares": 10, "cost": 180 }
  ],
  "colours": "red-up",
  "cwaKey": "",
  "moenvKey": "",
  "air": { "enabled": true, "station": "中山", "latitude": 25.033, "longitude": 121.5654, "notifyAt": 151 },
  "quake": { "enabled": true, "minMagnitude": 4.5, "notify": true },
  "warnings": { "enabled": true, "notify": true },
  "fuel": { "enabled": true }
}
```

代號寫法和股票小工具相同：`tw2330` 是上市、`two6488` 是上櫃、`usaapl` 是美股。提醒和持股用到的代號不必加進股票小工具的清單。

## 股價提醒

- 每 30 秒檢查一次。
- 一個條件成立時通知一次，例如漲破 `above`、跌破 `below`，或今日漲跌幅超過 `changePct`（±%）。
- 條件要先回到不成立，之後再次成立才會再通知；每天重新計算。
- agent 重新啟動後，仍成立的條件會再通知一次。

## 持股損益

推送到 `tw-holdings`：

1. 前面先列每種幣別的今日損益和未實現損益。
2. 接著每檔股票一列。台股持股是整張時，顯示為「2張」。
3. 顏色預設紅漲綠跌（`"colours": "green-up"` 可改成綠漲紅跌）。

股數和成本只存在電腦上。

## 台股盤中走勢

- 證交所 MIS 沒有提供個股分鐘資料，所以由 agent 在台股交易時段（週一至週五 08:55–13:35）每 30 秒記錄一次成交價。
- 股票小工具切到圖表模式時，台股就會顯示當天的走勢。
- 走勢從 agent 當天開始記錄的時間算起；當天的資料存在 `%LOCALAPPDATA%\PhoneBox\tw-ticks.json`，重新啟動不會遺失。
- 國定假日不開市，所以不會有資料。

## 空氣品質、地震、天氣警特報、油價

| 推送的值 | 內容 | 資料來源 |
|---|---|---|
| `tw-aqi` | AQI、狀態、PM2.5；超過 `notifyAt` 時通知 | 填了 `moenvKey`：環境部測站（`station`）。沒填：Open-Meteo 模型（`latitude`/`longitude`） |
| `tw-quake` | 最近 5 筆地震；新的地震會通知 | 填了 `cwaKey`：氣象署顯著有感地震報告（含最大震度）。沒填：USGS |
| `tw-warnings` | 颱風、豪雨等警特報和影響地區；新的警特報會通知 | 氣象署，需要 `cwaKey` |
| `tw-fuel` | 92、95、98 無鉛和超級柴油，括號內是和上次調價相比的漲跌 | 台灣中油（不需 key） |

API key 申請方式：

- 氣象署：在 <https://opendata.cwa.gov.tw> 註冊會員，然後在「取得授權碼」頁面取得。
- 環境部：在 <https://data.moenv.gov.tw> 註冊會員，然後申請 API Key。

政府資料依政府資料開放授權條款第 1 版使用。

## 在手機上顯示

在設定頁的版面編輯器中，為每個值加一個「Pushed value」小工具，鍵（key）填 `tw-holdings`、`tw-aqi`、`tw-quake`、`tw-warnings` 或 `tw-fuel`。

- 清單類的值（持股、地震、警特報、油價）會自動以清單顯示。
- 空氣品質會以大數字顯示，並依 AQI 等級變色。

## 上游更新檢查

`scripts\upstream-check.ps1 -Register` 會建立一個 Windows 排程，每週一 09:00 執行（電腦當時沒開機的話，就在下次有機會時執行）：

- 上游（ersinkoc/phonebox）有 fork 還沒有的 commit 時，手機會收到通知。
- 之後執行 `scripts\fork-sync.ps1` 同步並發版。
- 移除排程：`scripts\upstream-check.ps1 -Unregister`。
