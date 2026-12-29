# AchievoLab 待辦事項

所有待辦事項只記錄在這個檔案。其他文件只放連結，不另列清單；程式碼裡也不留 `TODO` / `FIXME` 註解。

## 整理記錄

| 日期 | 涵蓋到的 commit | 範圍 |
|---|---|---|
| 2026-12-29 | `f3336cf` | 全部程式碼 review、NuGet、測試、全部文件。舊版 TODO 的項目逐一核對後，有效的留在下面，其餘已結案 |

**下次整理時不必重掃整個 repo**，只看上次之後的變更：

```powershell
git log --oneline f3336cf..HEAD
git diff f3336cf..HEAD --stat
```

整理完在上表加一列，並把上面指令裡的 commit 換成新的。已完成的項目直接刪除（歷史看 `git log`）；決定不做的移到「已確認、決定不修」並寫下原因。

## 索引

| ID | 項目 | 類型 | 優先 |
|---|---|---|---|
| [V-1](#v-1-實機操作確認) | 實機操作確認 | 驗證 | 高 |
| [V-2](#v-2-auto-mouse-是否真的防止閒置) | Auto Mouse 是否真的防止閒置 | 驗證 | 中 |
| [T-1](#t-1-ratelimiter-有三個設定沒有作用) | `RateLimiter` 有三個設定沒有作用 | 清理 | 中 |
| [T-2](#t-2-封面下載的實際並發上限是-4) | 封面下載的實際並發上限是 4 | 效能 | 低 |
| [T-3](#t-3-winui-時期的封裝檔) | WinUI 時期的封裝檔 | 清理 | 低 |
| [T-4](#t-4-launch-game-的-uri--exe-分支沒有資料來源) | Launch Game 的 URI / exe 分支沒有資料來源 | 功能 | 低 |
| [T-5](#t-5-readme-截圖過時) | README 截圖過時 | 文件 | 低 |
| [T-6](#t-6-升級到-net-11) | 升級到 .NET 11 | 升級 | 低 |

## 需要人工驗證

自動測試與 Native AOT 發佈都已通過，但 2026-12-29 的修正沒有實際開啟過視窗（會用到真實的 Steam 帳號與資料）。

### V-1 實機操作確認

用 Release 版各試一次：

- 三個程式：關閉再開，視窗回到原位；標題列與工作列有圖示。
- AnSAM：切換語言時封面與標題會跟著換；搜尋中切換語言，清除搜尋後其他遊戲也是新語言；Launch by App ID。
- RunGame：Store 的確認視窗列出成就與統計值；排程解鎖後圖示變成彩色；視窗縮小時清單可以水平捲動；同時編輯統計值與成就再 Store。
- MyOwnGames：掃描中途停止、關閉視窗後，已取得的名稱仍在；輸入另一個 SteamID 時，舊清單會改名備份。

### V-2 Auto Mouse 是否真的防止閒置

`RunGame/Services/MouseMoverService.cs` 改用 `SendInput`。Steam 或遊戲是否因此不判定為閒置，還沒有實測。

## 待辦

### T-1 RateLimiter 有三個設定沒有作用

`MyOwnGames/appsettings.json` 的 `MaxCallsPerMinute`、`JitterMinSeconds`、`JitterMaxSeconds` 會被讀取，但 `SteamApiService` 只呼叫 `WaitSteamAsync`，所以只有 `Steam*` 三個設定有效。可以移除 `RateLimiterService.WaitAsync` 與這三個設定。

### T-2 封面下載的實際並發上限是 4

`SharedImageService` 允許 10 個同時下載，但它建立的 `GameImageCache` 沿用預設 `maxConcurrency: 4`，所以三個 CDN 加起來最多 4 個。舊 TODO 建議把 10 調高，那不會有任何效果；要調的是後者。調整前先量測首次載入時間與 429/403 的比例。

### T-3 WinUI 時期的封裝檔

`AnSAM/Package.appxmanifest`、`MyOwnGames/Package.appxmanifest` 與兩個專案 `Properties/launchSettings.json` 裡的 `MsixPackage` profile，都是 MSIX 封裝用的，目前的 csproj 不使用。確定不再出 MSIX 就可以刪除。

### T-4 Launch Game 的 URI / exe 分支沒有資料來源

`GameCacheService` 建立 `SteamAppData` 時只填 AppID 與名稱，`UriScheme`、`ExePath`、`Arguments` 永遠是空的，所以 Launch Game 一律走 `steam://run/<id>`。二選一：從 Steam 取得這些資料，或把 `LaunchTargetResolver` 簡化成只有 Steam 這條路。

### T-5 README 截圖過時

`docs/images/` 的截圖是 2025-08 的 WinUI 版，現在的介面是 Avalonia，工具列已經不同。

### T-6 升級到 .NET 11

專案留在 .NET 10，所以 `Microsoft.Extensions.*`、`System.Threading.RateLimiting`、`Microsoft.Bcl.AsyncInterfaces` 停在 10.0.x，沒有升到 11.0.x。要升 `TargetFramework` 時再一起處理。

## 已確認、決定不修

列在這裡是為了下次不用再查一次。

| 項目 | 原因 |
|---|---|
| CDN 的「選擇」與「計數」不是同一個 atomic 動作，狀態列的數字可能短暫超過上限 | 只影響顯示；實際連線數由 `DomainRateLimiter` 限制 |
| 快取的圖片永不過期 | 刻意的設計，過期會大量增加對 Steam CDN 的下載 |
| 語言資料夾裡可能有英文圖片 | Steam 對沒有在地化封面的遊戲就是回傳英文圖 |
| 依成功率動態調整 CDN 優先順序、主動選用 WebP | 回應 429/403 的 CDN 已會暫時封鎖，其他錯誤會換下一個網址；請求的 `Accept` 已包含 WebP，回傳什麼格式由伺服器決定 |
| Steam client 沒有 `ISteamUserStats013` 時 RunGame 不能用 | 舊版介面的 vtable 位置不同，硬用會把鎖定與解鎖對調 |
| RunGame 關閉時，若排程寫入在 Steam 端卡住超過 2 秒，就不再等它 | 不等的話視窗會關不掉；正常寫入遠低於 2 秒 |
| Cascading（解鎖成就時連帶調高統計值，並解鎖門檻不高於它的其他成就）預設關閉 | 實驗性功能，只寫死支援一款遊戲（AppID 1295480），可能解鎖到使用者沒選的成就 |

## 文件索引

- [README.md](README.md)：使用者說明
- [CLAUDE.md](CLAUDE.md)：建置、測試、發佈指令
- [docs/architecture.md](docs/architecture.md)：系統架構、快取、RunGame 寫入流程
- [docs/development-guide.md](docs/development-guide.md)：實作規範、測試寫法、套件升級注意事項
- [docs/tip-delete-reserved-filename.md](docs/tip-delete-reserved-filename.md)：刪除 `NUL` 等保留檔名
