// 快遞管理頁（Views/Parcels/Manage.cshtml）的互動。
//
// 所有寫入都呼叫 /api/admin/parcels（和 Swagger 同一組 API），規則與中文訊息都在伺服器端的 ParcelService。
// CSRF：/api 的 POST 必須帶 X-Requested-With 標頭（見 Services/CsrfProtection.cs），api() 會自動加上。
// 安全：畫面文字一律用 textContent 放進畫面，不用 innerHTML，品項描述裡的 < > 不會被當成 HTML 執行。
(function () {
    'use strict';

    const baseUrl = '/api/admin/parcels';
    const registerModal = bootstrap.Modal.getOrCreateInstance(document.getElementById('registerModal'));
    const statusModal = bootstrap.Modal.getOrCreateInstance(document.getElementById('statusModal'));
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
        sessionStorage.setItem('parcels.message', text);
        window.location.reload();
    }

    const pendingMessage = sessionStorage.getItem('parcels.message');
    if (pendingMessage) {
        sessionStorage.removeItem('parcels.message');
        showMessage(pageMessage, pendingMessage, false);
    }

    // ── 登記代收 ──

    const registerForm = document.getElementById('registerForm');
    const registerError = document.getElementById('registerFormError');

    document.getElementById('registerParcelButton').addEventListener('click', function () {
        hideMessage(registerError);
        registerForm.reset();
        registerModal.show();
    });

    registerForm.addEventListener('submit', async function (event) {
        event.preventDefault();
        hideMessage(registerError);

        const householdValue = document.getElementById('parcelHousehold').value;
        const payload = {
            householdId: householdValue ? Number(householdValue) : null,
            carrier: document.getElementById('parcelCarrier').value,
            trackingNumber: document.getElementById('parcelTracking').value,
            description: document.getElementById('parcelDescription').value,
            receivedAt: document.getElementById('parcelReceivedAt').value || null
        };

        const submit = document.getElementById('registerSubmit');
        submit.disabled = true;
        const result = await api('POST', baseUrl, payload);
        submit.disabled = false;

        if (!result.ok) {
            showMessage(registerError, result.body.message || '登記失敗，請稍後再試。', true);
            return;
        }

        registerModal.hide();
        reloadWithMessage(result.body.message || '已登記快遞。');
    });

    // ── 標記已領取 / 已退回 ──

    const statusForm = document.getElementById('statusForm');
    const statusError = document.getElementById('statusFormError');
    const pickupFields = document.getElementById('pickupFields');
    const returnFields = document.getElementById('returnFields');
    let statusAction = null;   // { id, kind: 'pickup' | 'return' }

    function openStatusForm(button, kind) {
        const row = button.closest('tr[data-parcel-id]');
        statusAction = { id: row.dataset.parcelId, kind: kind };
        hideMessage(statusError);
        statusForm.reset();

        const isPickup = kind === 'pickup';
        document.getElementById('statusModalTitle').textContent = isPickup ? '標記已領取' : '標記退回';
        document.getElementById('statusParcelText').textContent = row.dataset.label;
        pickupFields.classList.toggle('d-none', !isPickup);
        returnFields.classList.toggle('d-none', isPickup);
        // 大部分是本人領取：預先填好「本人」，代領時再改。
        document.getElementById('pickedUpBy').value = isPickup ? '本人' : '';
        const submit = document.getElementById('statusSubmit');
        submit.textContent = isPickup ? '確認已領取' : '確認退回';
        submit.className = 'portal-btn ' + (isPickup ? 'portal-btn-primary' : 'portal-btn-danger');
        statusModal.show();
    }

    document.querySelectorAll('.pickup-parcel-btn').forEach(function (button) {
        button.addEventListener('click', function () { openStatusForm(button, 'pickup'); });
    });

    document.querySelectorAll('.return-parcel-btn').forEach(function (button) {
        button.addEventListener('click', function () { openStatusForm(button, 'return'); });
    });

    statusForm.addEventListener('submit', async function (event) {
        event.preventDefault();
        if (!statusAction) {
            return;
        }

        hideMessage(statusError);
        const isPickup = statusAction.kind === 'pickup';
        const payload = isPickup
            ? { pickedUpBy: document.getElementById('pickedUpBy').value }
            : { reason: document.getElementById('returnReason').value };

        const submit = document.getElementById('statusSubmit');
        submit.disabled = true;
        const result = await api('POST', baseUrl + '/' + statusAction.id + (isPickup ? '/pickup' : '/return'), payload);
        submit.disabled = false;

        if (!result.ok) {
            showMessage(statusError, result.body.message || '更新失敗，請稍後再試。', true);
            return;
        }

        statusModal.hide();
        reloadWithMessage(result.body.message || '已更新快遞狀態。');
    });

    // ── 匯出 CSV ──
    // 不直接開連結：資料超過一次匯出的上限時，API 回 400 + JSON，直接開連結會看到一整頁 JSON。
    // 先用 fetch 取檔，失敗就把中文訊息顯示在頁面上；成功再把檔案交給瀏覽器下載。
    const exportLink = document.getElementById('exportLink');
    exportLink.addEventListener('click', async function (event) {
        event.preventDefault();
        hideMessage(pageMessage);
        let response;
        try {
            response = await fetch(exportLink.href, { credentials: 'same-origin', headers: { 'X-Requested-With': 'XMLHttpRequest' } });
        } catch (error) {
            showMessage(pageMessage, '連線失敗，請確認網路後再試一次。', true);
            return;
        }

        if (!response.ok) {
            let message = '匯出失敗，請稍後再試。';
            try {
                message = (await response.json()).message || message;
            } catch (error) {
                // 回應不是 JSON 時沿用通用訊息。
            }
            showMessage(pageMessage, message, true);
            return;
        }

        // 檔名從 Content-Disposition 取（伺服器用 filename*=UTF-8'' 送中文檔名）；取不到就用預設名稱。
        const disposition = response.headers.get('Content-Disposition') || '';
        const encodedName = /filename\*=UTF-8''([^;]+)/i.exec(disposition);
        const plainName = /filename="?([^";]+)"?/i.exec(disposition);
        const fileName = encodedName ? decodeURIComponent(encodedName[1]) : (plainName ? plainName[1] : 'parcels.csv');

        const url = URL.createObjectURL(await response.blob());
        const anchor = document.createElement('a');
        anchor.href = url;
        anchor.download = fileName;
        document.body.appendChild(anchor);
        anchor.click();
        anchor.remove();
        URL.revokeObjectURL(url);
    });
})();
