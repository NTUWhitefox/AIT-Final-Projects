# 實驗資料說明

給整理與分析資料的人。說明每次執行留下哪些檔案、主要指標怎麼算、哪些欄位可以回頭補算其他指標。現場操作見 `StudyDayGuide.md`。

## 主要指標

**碰撞率**與**錯轉率**是主要指標，兩者在 `runs.csv` 每趟一列直接給出，也能從 `events.csv` 逐筆重算。

- **碰撞**只計騎士碰到車輛或行人，牆面與路緣不算。同一個物體持續接觸只算一次，分開後再碰算新的一次。
  - `collisions_per_km`、`collisions_per_10min` 是兩種常用的標準化。
  - `collisions_scheduled_event` 是撞到正在進行的排程事件對象（前車急煞、臨停駛出、轉角行人、側後超車），其餘是背景車流與行人。
- **錯轉率**依 `ExperimentDesign.md` 的定義：錯轉數除以計分轉彎數。依指示完成的轉彎、走錯的出口、該轉卻直行各計一次分母。正確直行和沒遇到的路口不計。
  - `wrong_turn_rate` 用上述定義，`wrong_rate_all_junctions` 另以所有經過的路口為分母供參考。
  - 錯轉依類型拆成 `missed_turn`（該轉沒轉）、`wrong_side`（轉錯邊）、`turned_instead_of_straight`（該直行卻轉彎）、`u_turn`、`wrong_exit_same_side`（同側但進錯出口）。
  - 自由騎行條件 1、4 沒有導航，錯轉欄位為 0 且分母為 0，分析時排除。

同一位受試者的多趟、多個路口與多次碰撞是重複觀測，分析以受試者為單位配對比較，不要把每個事件當成獨立樣本。

## 檔案

每次開程式產生一個資料夾 `RideTests/<UTC 日期時間>-<代碼>/`。Editor 執行在專案的 `Personal/RideTests/`，執行檔在 `%USERPROFILE%\AppData\LocalLow\DefaultCompany\VR-Motor-Street-Riding\RideTests\`。

| 檔案 | 內容 |
|---|---|
| `runs.csv` | 每趟一列的摘要，含試乘（`condition=0`）與正式條件 1–5 |
| `../all_runs.csv` | 與 `runs.csv` 同格式，跨資料夾累積。第一欄 `session_folder` 可對回原資料夾 |
| `events.csv` | 所有事件，`t_s,event,detail`。detail 是 `key=value` 以 `;` 或 `, ` 分隔 |
| `telemetry.csv` | 騎士狀態，研究場景至少 50 Hz |
| `actors.csv` | 騎士 50 m 內所有車輛與行人，10 Hz |
| `frames.csv` | 每一畫面的 CPU 幀間隔，檢查效能 |
| `session.json` | 啟動時的設定、裝置、路網 |

所有檔案的 `t_s` 是同一個時鐘（程式啟動後秒數），可以直接對齊。

## runs.csv

| 欄位 | 說明 |
|---|---|
| `participant`, `condition`, `condition_key`, `repetition` | 受試者、條件（0 試乘、1–5）、條件代號、這個條件第幾次 |
| `result` | `complete` 時間到完成；`aborted` 人員中止；`practice_end` 試乘結束；`app_closed` 程式關閉時未結束；`closed_*` 其他方式結束 |
| `active_s`, `distance_m`, `mean_speed_kph`, `max_speed_kph` | 只計真正騎行的時間與距離，暫停不算 |
| `collisions*` | 見上方主要指標 |
| `junction_decisions`, `turn_decisions`, `wrong_turns`, `wrong_turn_rate` 及錯轉類型 | 見上方主要指標 |
| `hazards_presented` | 這趟實際呈現的排程事件數 |
| `cues_turn`, `cues_front`, `cues_rear` | 實際送到騎士的提示次數（震動或畫面代替） |
| `wall_hits` | 碰到牆或路緣、由程式協助轉回道路的次數 |
| `phone`, `haptic_turn`, `haptic_alert`, `limit_s` 及設定欄 | 這趟的條件設定 |

只用 `result=complete` 的列做主分析。`aborted` 列保留作為中止紀錄。

## events.csv 中與主要指標有關的事件

- **`contact`**：每次碰撞一筆。`kind`（vehicle／pedestrian）、`actor`、`x`、`z`、`rider_mps`、`other_mps`、`closing_mps`（相對接近速度）、`bearing_deg` 與 `side`（對方在騎士的前／後／左／右）、碰撞當下的 `steering`／`throttle`／`brake`、`scheduled_event`、`since_front_cue_s` 與 `since_rear_cue_s`（距上一次警示幾秒，`na` 表示這趟還沒有）。
- **`navigation_decision`**：每個經過的導航路口一筆。`correct`、`counted_turn`、`expected_turn` 與 `chosen_turn`（-1 左、0 直、1 右、2 迴轉）、`error_type`、`phone_guidance`、`rider_mps`、位置、`cue_count` 與 `cue_first_m`、`cue_first_s_before`（這個路口的轉向震動次數、第一次發出時離路口幾公尺、在做出選擇前幾秒）。
- **`haptic_cue`**：每次提示請求一筆。`status` 為 `sent`／`delayed`／`visual_only` 才算送到騎士；`disabled` 表示該條件沒開這種提示。前方警示的 `reason` 帶有對象種類、TTC、距離、相對位置與騎士轉向率，可用來檢查誤報。
- **`formal_condition`**、`study_run_complete`、`study_run_abort`、`study_run_summary`：每趟的開始、結束與摘要。
- **`hazard_*`、`curb_*`、`corner_*`、`blind_spot_*`**：排程事件的安排、呈現與結果，含未呈現的原因。

## telemetry.csv 可補算的指標

前 32 欄是原有欄位：速度、加速度、油門／煞車／轉向輸入、位置、車頭方向、頭部位置與旋轉等。第 33 欄起：

| 欄位 | 用途 |
|---|---|
| `participant`, `condition`, `practice_stage`, `run_active_s`, `run_active`, `menu_open` | 切出每一趟的有效騎行片段 |
| `collisions`, `collisions_vehicle` | 累計碰撞數，可對時間作圖 |
| `on_road` | 騎士是否在車道範圍內 |
| `nav_active`, `nav_next_turn_m`, `nav_next_turn_dir`, `nav_decisions_wrong`, `nav_turns_counted`, `phone_visible` | 接近路口時的速度與頭部動作 |
| `front_ttc_s`, `front_target` | 與前方威脅的預測接觸時間，可算最小 TTC |
| `lead_gap_m`, `lead_speed_mps` | 同一行進線上前車的車距與車速，可算車頭時距 |
| `nearest_vehicle_m`, `nearest_pedestrian_m` | 與最近車輛、行人的車身間距，可算近距離接觸 |
| `haptic_busy` | 把手正在震動 |
| `head_yaw_deg`, `head_pitch_deg` | 頭部相對車身的左右與上下角度，可估低頭看手機、轉頭看後照鏡 |

`actors.csv` 每列一個對象：`actor`、`kind`、位置、方向、速度、與騎士的車身間距，以及在騎士座標下的前後 `rel_lon_m` 與左右 `rel_lat_m`。需要事後重新定義衝突或近距離事件時用它。

## 版本

2026-12-13 起 `session.json` 的 `schema` 為 `ait-first-ride-v3`。之前的紀錄沒有第 33 欄以後的欄位、`actors.csv` 與 `runs.csv`。前方警示的判斷也在同一天修改，之前紀錄中的前方警示次數不能直接與之後比較。
