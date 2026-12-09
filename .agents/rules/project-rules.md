---
trigger: always_on
---

### 1. 環境與硬體安全底線
- 本專案（`Mse8EcuSimulator`）對接 32-bit ETAS INCA 7.2.4 COM-API，所有 `dotnet build` / `dotnet run` 指令必須指定 `-r win-x86`（`PlatformTarget=x86`）。
- 嚴禁在自動化測試或診斷中強制終止 `Inca.exe`、呼叫 `Inca.Close()` 或修改硬體介面卡設定，僅允許連接已開啟的 Experiment 進行量測。
- 需要查閱官方 INCA COM-API 規格時，可使用 `hh.exe -decompile "%TEMP%\inca_chm_doc" "C:\ETAS\INCA7.2\cebra\INCA Tool-API Documentation.chm"` 解開至系統暫存資料夾查閱，完成後務必刪除該暫存資料夾，嚴禁解壓至專案目錄內。

### 2. 操作範圍與終端機執行限制
- 工作範圍僅限 `Mse8EcuSimulator` 目錄；禁止使用 PowerShell 的 `Get-ChildItem` 或 `dir` 指令搜尋檔案。所有對專案的分析必須透過內建檔案檢索工具，且絕對禁止讀取任何位於 `bin/` 或 `obj/` 目錄下的檔案。
- 執行終端機指令時，每次只呼叫一條獨立指令（例如分開執行 `dotnet build` 與 `dotnet run`），嚴禁使用 `;` 或 `&&` 串接多條指令。

### 3. 自動化驗證機制
- 專案已具備 `--auto-diag <秒數>` 無人值守測試參數（自動連線現有 Experiment、僅訂閱實際存在的可用訊號並略過無效標籤、錄製滿指定秒數後自動 Flush `inca_perf_trace.csv`、釋放 COM 物件並正常關閉視窗）。修改連線或輪詢邏輯後，可直接呼叫此參數進行自動實測驗證。

### 4. 回覆精簡與 Token 節省規範
- 請直接修改程式碼，不需要解釋原理與分析過程。
- 對話框中僅輸出修改的關鍵片段或精簡結果摘要，不要重複輸出未更動的完整檔案內容。