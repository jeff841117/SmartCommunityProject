-- 0002_CleanLegacyEquipmentData：一次性修正舊展示資料裡的設備異常值。
--
-- 以前這三個 UPDATE 寫在 EquipmentRepository，每次「讀取設備清單」都會執行一次（讀取時順便改資料）。
-- 新增與修改設備時，EquipmentService 已經會在後端驗證種類、可用時間與開放時段，
-- 所以異常值只可能來自舊資料，修正一次就夠了。
UPDATE Equipment
SET EquipmentCategory = N'場館'
WHERE EquipmentCategory IS NULL
   OR EquipmentCategory NOT IN (N'場館', N'場地', N'其他');

UPDATE Equipment
SET AvailableTime = 60
WHERE AvailableTime < 1
   OR AvailableTime > 1440;

UPDATE Equipment
SET OpenTime = '09:00',
    CloseTime = '18:00'
WHERE OpenTime >= CloseTime;
