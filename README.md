# YGO區網版

使用Windows上的YgoMaster v1.80，讓同一個區網或VPN的玩家進入同一台主機的決鬥房間。

## 下載與遊玩

1. 在每台電腦備妥相容的Steam版Master Duel及完整遊戲資料。這個版本對應PC遊戲2.9.0。
2. 從[最新發行版](https://github.com/jaybrian4143-crypto/YGO/releases/latest)下載單一程式 **YGO-LAN.exe**。已有本地遊戲副本時，可將程式放在該副本的masterduel.exe旁以沿用原有進度。放在其他地方會沿用上次使用的位置，或自動尋找Steam安裝，必要時請選取遊戲。
3. 雙方連入同一個區網或VPN。一人選擇和朋友共用的網路，按「開設主機」。初次開設時Windows可能要求同意設定該介面的防火牆。主機要保持開啟。
4. 朋友雙擊同一版本，選主機後按「加入主機」。VPN若不轉送廣播，主機可按「複製邀請碼」，朋友貼上即可。這個邀請碼用來連到主機；進入遊戲後，在「DUEL → Duel Room (PvP)」建立或加入遊戲房間。

主機與朋友必須能經所選網路互相連線。探索和邀請使用UDP 4987，遊戲使用TCP 4988與4989。邀請碼可在不支援廣播的網路使用，雙方仍須有點對點連線權限。房間和進度保存在當次所選主機。請從同一個主機位址重新加入，以使用原有玩家身分。

## 商店與更新

開啟啟動器會查詢這個倉庫最新的正式GitHub Release。有新版時會顯示通知，可開啟發行頁下載。離線時仍可進行相同版本的區網遊戲。請關閉舊遊戲及主機後開啟新版程式；程式會安裝隨附的商店及卡表，保留既有玩家存檔。不同整合版本或商店指紋的玩家會在進遊戲前看到提示。

本版收錄截至2026年12月5日能核對的商品。當期核對範圍、載入數量與來源見[商品更新紀錄](CATALOG.md)。

## 發布更新

維護者可修改catalog裡的商品檔和相關卡表，並在VERSION提高三段式版號。Windows需要Python 3.10以上與.NET Framework 4.8。建置流程會從上游下載固定版本、核對SHA-256，並產生一個包含遊戲模組的Windows啟動器。

在倉庫根目錄執行：

~~~powershell
python build.py --test
~~~

將已測試的修改提交並推送後，再從GitHub建立正式Release。標籤使用v加上VERSION的數字，並上傳build下對應版號資料夾中的YGO-LAN.exe。將這個Release設為Latest。選擇草稿或預發行不會觸發一般玩家的更新通知。Steam客戶端、玩家資料及身分設定不屬於發行內容。

上游專案為[pixeltris/YgoMaster](https://github.com/pixeltris/YgoMaster)。原版程式授權收錄於[YgoMaster-LICENSE.txt](YgoMaster-LICENSE.txt)。
