// 公告管理頁（Views/Announcements/Manage.cshtml）的互動。
//
// 所有寫入都呼叫 /api/admin/announcements（和 Swagger 同一組 API），規則與中文訊息都在伺服器端的 AnnouncementService。
// CSRF：/api 的 POST / PUT 必須帶 X-Requested-With 標頭（見 Services/CsrfProtection.cs），api() 會自動加上。
// 安全：伺服器回來的文字一律用 textContent 放進畫面，不用 innerHTML，公告內容裡的 < > 不會被當成 HTML 執行。
(function () {
    'use strict';

    const baseUrl = '/api/admin/announcements';
    const announcementModal = bootstrap.Modal.getOrCreateInstance(document.getElementById('announcementModal'));
    const previewModal = bootstrap.Modal.getOrCreateInstance(document.getElementById('previewModal'));
    const pageMessage = document.getElementById('pageMessage');

    // 呼叫 API：回傳 { ok, body }。網路錯誤或伺服器回非 JSON 時給通用訊息。
    async function api(method, url, data) {
        const options = {
            method: method,
            headers: { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' },
            credentials: 'same-origin'
        };
        if (data !== undefined) {
            options.headers['Content-Type'] = 'application/json';
            options.body = JSON.stringify(data);
        }

        try {
            const response = await fetch(url, options);
            const body = await response.json();
            return { ok: response.ok && body.success !== false, body: body };
        } catch (error) {
            return { ok: false, body: { message: '連線失敗，請確認網路後再試一次。' } };
        }
    }

    function showMessage(element, text, isError) {
        element.textContent = text;
        element.classList.remove('d-none', 'alert-success', 'alert-danger');
        element.classList.add(isError ? 'alert-danger' : 'alert-success');
    }

    function hideMessage(element) {
        element.classList.add('d-none');
        element.textContent = '';
    }

    // 操作成功後重新整理頁面，並把成功訊息帶到下一頁顯示（存在 sessionStorage，只顯示一次）。
    function reloadWithMessage(text) {
        sessionStorage.setItem('announcements.message', text);
        window.location.reload();
    }

    const pendingMessage = sessionStorage.getItem('announcements.message');
    if (pendingMessage) {
        sessionStorage.removeItem('announcements.message');
        showMessage(pageMessage, pendingMessage, false);
    }

    // 伺服器的時間（2026-12-11T09:00:00）轉成 datetime-local 輸入框要的格式（2026-12-11T09:00），以及畫面顯示格式。
    function toInputValue(value) {
        return value ? value.substring(0, 16) : '';
    }

    function toDisplay(value) {
        return value ? value.substring(0, 16).replace('T', ' ').replace(/-/g, '/') : '';
    }

    function rowOf(button) {
        return button.closest('tr[data-announcement-id]');
    }

    async function loadAnnouncement(row) {
        const result = await api('GET', baseUrl + '/' + row.dataset.announcementId);
        if (!result.ok) {
            showMessage(pageMessage, result.body.message || '讀取公告失敗，請重新整理頁面。', true);
            return null;
        }
        return result.body.data;
    }

    // ── 新增 / 編輯 ──

    const form = document.getElementById('announcementForm');
    const formError = document.getElementById('announcementFormError');
    const buildingOptions = document.getElementById('buildingOptions');
    const audienceAll = document.getElementById('audienceAll');
    const audienceBuildings = document.getElementById('audienceBuildings');

    function syncAudience() {
        buildingOptions.classList.toggle('d-none', !audienceBuildings.checked);
    }

    audienceAll.addEventListener('change', syncAudience);
    audienceBuildings.addEventListener('change', syncAudience);

    function openForm(item) {
        hideMessage(formError);
        form.reset();
        document.getElementById('announcementId').value = item ? item.id : '';
        document.getElementById('announcementModalTitle').textContent = item ? '編輯公告' : '新增公告';
        document.querySelectorAll('.building-option').forEach(function (box) { box.checked = false; });

        if (item) {
            document.getElementById('announcementTitle').value = item.title;
            document.getElementById('announcementContent').value = item.content;
            document.getElementById('announcementCategory').value = String(item.category);
            document.getElementById('announcementPinned').checked = item.isPinned;
            document.getElementById('announcementPublishAt').value = toInputValue(item.publishAt);
            document.getElementById('announcementExpireAt').value = toInputValue(item.expireAt);
            audienceBuildings.checked = item.buildings.length > 0;
            audienceAll.checked = item.buildings.length === 0;
            item.buildings.forEach(function (building) {
                const box = document.getElementById('building-' + building);
                if (box) {
                    box.checked = true;
                }
            });
        }

        syncAudience();
        announcementModal.show();
    }

    document.getElementById('createAnnouncementButton').addEventListener('click', function () {
        openForm(null);
    });

    form.addEventListener('submit', async function (event) {
        event.preventDefault();
        hideMessage(formError);

        // 選了「指定棟別」卻沒勾任何一棟：在送出前提醒，避免誤發成全體公告。
        const buildings = audienceBuildings.checked
            ? Array.from(document.querySelectorAll('.building-option:checked')).map(function (box) { return box.value; })
            : [];
        if (audienceBuildings.checked && buildings.length === 0) {
            showMessage(formError, '請至少勾選一個棟別，或改選「全體住戶」。', true);
            return;
        }

        const id = document.getElementById('announcementId').value;
        const payload = {
            title: document.getElementById('announcementTitle').value,
            content: document.getElementById('announcementContent').value,
            category: Number(document.getElementById('announcementCategory').value),
            isPinned: document.getElementById('announcementPinned').checked,
            publishAt: document.getElementById('announcementPublishAt').value || null,
            expireAt: document.getElementById('announcementExpireAt').value || null,
            buildings: buildings
        };

        const submit = document.getElementById('announcementSubmit');
        submit.disabled = true;
        const result = id ? await api('PUT', baseUrl + '/' + id, payload) : await api('POST', baseUrl, payload);
        submit.disabled = false;

        if (!result.ok) {
            showMessage(formError, result.body.message || '儲存失敗，請稍後再試。', true);
            return;
        }

        announcementModal.hide();
        reloadWithMessage(result.body.message || '已儲存公告。');
    });

    // ── 列表上的按鈕 ──

    document.querySelectorAll('.edit-announcement-btn').forEach(function (button) {
        button.addEventListener('click', async function () {
            const item = await loadAnnouncement(rowOf(button));
            if (item) {
                openForm(item);
            }
        });
    });

    document.querySelectorAll('.preview-announcement-btn').forEach(function (button) {
        button.addEventListener('click', async function () {
            const item = await loadAnnouncement(rowOf(button));
            if (!item) {
                return;
            }

            const category = document.getElementById('previewCategory');
            category.textContent = item.categoryText;
            category.className = 'announcement-category announcement-category-' + item.category;
            document.getElementById('previewPin').classList.toggle('d-none', !item.isPinned);
            document.getElementById('previewMeta').textContent = toDisplay(item.publishAt) + ' · ' + item.audienceText;
            document.getElementById('previewTitle').textContent = item.title;
            document.getElementById('previewContent').textContent = item.content;
            document.getElementById('previewCard').classList.toggle('is-emergency', item.category === 4);
            document.getElementById('previewSchedule').textContent =
                '狀態：' + item.statusText + '。上架 ' + toDisplay(item.publishAt) + '，' +
                (item.expireAt ? '下架 ' + toDisplay(item.expireAt) + '。' : '長期公告。');
            previewModal.show();
        });
    });

    document.querySelectorAll('.withdraw-announcement-btn').forEach(function (button) {
        button.addEventListener('click', async function () {
            const row = rowOf(button);
            if (!window.confirm('確定要下架「' + row.dataset.title + '」嗎？下架後住戶就看不到，也不能再修改。')) {
                return;
            }

            button.disabled = true;
            const result = await api('POST', baseUrl + '/' + row.dataset.announcementId + '/withdraw');
            button.disabled = false;
            if (!result.ok) {
                showMessage(pageMessage, result.body.message || '下架失敗，請稍後再試。', true);
                return;
            }
            reloadWithMessage(result.body.message || '已下架公告。');
        });
    });
})();
