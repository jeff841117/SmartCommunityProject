// 帳單管理頁（Views/Bills/Manage.cshtml）的互動。
//
// 所有寫入都呼叫 /api/admin/bills（和 Swagger 同一組 API），規則與中文訊息都在伺服器端的 BillService。
// CSRF：/api 的 POST / DELETE 必須帶 X-Requested-With 標頭（見 Services/CsrfProtection.cs），api() 會自動加上。
// 安全：畫面文字一律用 textContent 放進畫面，不用 innerHTML。
(function () {
    'use strict';

    const baseUrl = '/api/admin/bills';
    const batchModal = bootstrap.Modal.getOrCreateInstance(document.getElementById('batchModal'));
    const createModal = bootstrap.Modal.getOrCreateInstance(document.getElementById('createModal'));
    const payModal = bootstrap.Modal.getOrCreateInstance(document.getElementById('payModal'));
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
        sessionStorage.setItem('bills.message', text);
        window.location.reload();
    }

    const pendingMessage = sessionStorage.getItem('bills.message');
    if (pendingMessage) {
        sessionStorage.removeItem('bills.message');
        showMessage(pageMessage, pendingMessage, false);
    }

    // 金額欄位：空白送 null（伺服器回「請填寫金額。」）；其他照原樣送字串轉數字，交給伺服器檢查小數位數。
    function amountValue(id) {
        const text = document.getElementById(id).value.trim();
        return text === '' ? null : Number(text);
    }

    function valueOrNull(id) {
        return document.getElementById(id).value || null;
    }

    // 送出表單：成功就關掉視窗並重新整理；失敗把中文訊息顯示在視窗裡。
    async function submitForm(modal, errorElement, submitButton, method, url, payload) {
        hideMessage(errorElement);
        submitButton.disabled = true;
        const result = await api(method, url, payload);
        submitButton.disabled = false;
        if (!result.ok) {
            showMessage(errorElement, result.body.message || '操作失敗，請稍後再試。', true);
            return;
        }

        modal.hide();
        reloadWithMessage(result.body.message || '已完成。');
    }

    // ── 批次產生管理費 ──

    const batchError = document.getElementById('batchFormError');
    document.getElementById('batchButton').addEventListener('click', function () {
        hideMessage(batchError);
        batchModal.show();
    });

    document.getElementById('batchForm').addEventListener('submit', function (event) {
        event.preventDefault();
        submitForm(batchModal, batchError, document.getElementById('batchSubmit'), 'POST', baseUrl + '/management-fees', {
            period: valueOrNull('batchPeriod'),
            amount: amountValue('batchAmount'),
            dueDate: valueOrNull('batchDueDate')
        });
    });

    // ── 單筆新增 ──

    const createError = document.getElementById('createFormError');
    document.getElementById('createButton').addEventListener('click', function () {
        hideMessage(createError);
        createModal.show();
    });

    document.getElementById('createForm').addEventListener('submit', function (event) {
        event.preventDefault();
        const household = document.getElementById('billHousehold').value;
        submitForm(createModal, createError, document.getElementById('createSubmit'), 'POST', baseUrl, {
            householdId: household ? Number(household) : null,
            billType: Number(document.getElementById('billType').value),
            period: valueOrNull('billPeriod'),
            amount: amountValue('billAmount'),
            dueDate: valueOrNull('billDueDate')
        });
    });

    // ── 標記已繳 ──

    const payError = document.getElementById('payFormError');
    let payingBillId = null;

    document.querySelectorAll('.pay-bill-btn').forEach(function (button) {
        button.addEventListener('click', function () {
            const row = button.closest('tr[data-bill-id]');
            payingBillId = row.dataset.billId;
            hideMessage(payError);
            document.getElementById('payBillText').textContent = row.dataset.label;
            payModal.show();
        });
    });

    document.getElementById('payForm').addEventListener('submit', function (event) {
        event.preventDefault();
        if (!payingBillId) {
            return;
        }

        submitForm(payModal, payError, document.getElementById('paySubmit'), 'POST', baseUrl + '/' + payingBillId + '/pay', {
            paymentMethod: Number(document.getElementById('payMethod').value),
            paidDate: valueOrNull('payDate')
        });
    });

    // ── 刪除未繳帳單 ──

    document.querySelectorAll('.delete-bill-btn').forEach(function (button) {
        button.addEventListener('click', async function () {
            const row = button.closest('tr[data-bill-id]');
            if (!window.confirm('確定要刪除這筆帳單嗎？\n' + row.dataset.label + '\n刪除後住戶就看不到這筆帳單。')) {
                return;
            }

            button.disabled = true;
            const result = await api('DELETE', baseUrl + '/' + row.dataset.billId);
            button.disabled = false;
            if (!result.ok) {
                showMessage(pageMessage, result.body.message || '刪除失敗，請稍後再試。', true);
                return;
            }
            reloadWithMessage(result.body.message || '已刪除帳單。');
        });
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
        const fileName = encodedName ? decodeURIComponent(encodedName[1]) : (plainName ? plainName[1] : 'bills.csv');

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
