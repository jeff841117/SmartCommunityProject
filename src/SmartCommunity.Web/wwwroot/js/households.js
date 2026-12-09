// 住戶管理頁（Views/Households/Index.cshtml）的互動。
//
// 所有寫入都呼叫 /api/households（和 Swagger 同一組 API），規則與中文訊息都在伺服器端的 HouseholdService。
// CSRF：/api 的 POST / PUT / DELETE 必須帶 X-Requested-With 標頭（見 Services/CsrfProtection.cs），api() 會自動加上。
// 安全：伺服器回來的文字一律用 textContent 放進畫面，不用 innerHTML，避免帳號名稱裡的特殊字元被當成 HTML 執行。
(function () {
    'use strict';

    const householdModalElement = document.getElementById('householdModal');
    const membersModalElement = document.getElementById('membersModal');
    const householdModal = bootstrap.Modal.getOrCreateInstance(householdModalElement);
    const membersModal = bootstrap.Modal.getOrCreateInstance(membersModalElement);

    // 目前在「管理成員」視窗裡的戶別編號；成員有異動時，關閉視窗會重新整理列表。
    let currentHouseholdId = null;
    let membersChanged = false;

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
        sessionStorage.setItem('households.message', text);
        window.location.reload();
    }

    const pendingMessage = sessionStorage.getItem('households.message');
    if (pendingMessage) {
        sessionStorage.removeItem('households.message');
        showMessage(document.getElementById('pageMessage'), pendingMessage, false);
    }

    // ── 新增 / 編輯戶別 ──

    const householdForm = document.getElementById('householdForm');
    const householdFormError = document.getElementById('householdFormError');

    function openHouseholdModal(row) {
        hideMessage(householdFormError);
        householdForm.reset();
        document.getElementById('householdId').value = row ? row.dataset.householdId : '';
        document.getElementById('householdModalTitle').textContent = row ? '編輯門牌：' + row.dataset.label : '新增戶別';
        if (row) {
            document.getElementById('householdBuilding').value = row.dataset.building;
            document.getElementById('householdFloor').value = row.dataset.floor;
            document.getElementById('householdUnit').value = row.dataset.unit;
        }
        householdModal.show();
    }

    document.getElementById('createHouseholdButton').addEventListener('click', function () {
        openHouseholdModal(null);
    });

    householdModalElement.addEventListener('shown.bs.modal', function () {
        document.getElementById('householdBuilding').focus();
    });

    householdForm.addEventListener('submit', async function (event) {
        event.preventDefault();
        hideMessage(householdFormError);

        const id = document.getElementById('householdId').value;
        const input = {
            building: document.getElementById('householdBuilding').value,
            floor: document.getElementById('householdFloor').value,
            unit: document.getElementById('householdUnit').value
        };

        const submitButton = document.getElementById('householdSubmit');
        submitButton.disabled = true;
        const result = id
            ? await api('PUT', '/api/households/' + id, input)
            : await api('POST', '/api/households', input);
        submitButton.disabled = false;

        if (!result.ok) {
            showMessage(householdFormError, result.body.message || '儲存失敗，請稍後再試。', true);
            return;
        }

        householdModal.hide();
        reloadWithMessage(result.body.message || '已儲存。');
    });

    // ── 列表上的按鈕（事件委派：一個監聽處理所有列） ──

    document.addEventListener('click', async function (event) {
        const button = event.target.closest('button');
        if (!button) {
            return;
        }

        const row = button.closest('tr[data-household-id]');
        if (!row) {
            return;
        }

        if (button.classList.contains('edit-household-btn')) {
            openHouseholdModal(row);
        } else if (button.classList.contains('manage-members-btn')) {
            openMembersModal(row);
        } else if (button.classList.contains('toggle-household-btn')) {
            const action = button.dataset.action;
            const verb = action === 'deactivate' ? '停用' : '啟用';
            if (!window.confirm('確定要' + verb + ' ' + row.dataset.label + ' 嗎？')) {
                return;
            }

            button.disabled = true;
            const result = await api('POST', '/api/households/' + row.dataset.householdId + '/' + action);
            button.disabled = false;
            if (!result.ok) {
                showMessage(document.getElementById('pageMessage'), result.body.message || verb + '失敗，請稍後再試。', true);
                window.scrollTo({ top: 0, behavior: 'smooth' });
                return;
            }

            reloadWithMessage(result.body.message || '已' + verb + '。');
        }
    });

    // ── 管理成員 ──

    const membersMessage = document.getElementById('membersMessage');
    const membersTableBody = document.getElementById('membersTableBody');

    async function openMembersModal(row) {
        currentHouseholdId = row.dataset.householdId;
        membersChanged = false;
        hideMessage(membersMessage);
        document.getElementById('membersModalTitle').textContent = '管理成員：' + row.dataset.label;
        document.getElementById('addMemberUserName').value = '';
        membersTableBody.replaceChildren(textRow('載入中…'));
        membersModal.show();

        const [detail] = await Promise.all([
            api('GET', '/api/households/' + currentHouseholdId),
            loadUnassignedAccounts()
        ]);
        if (!detail.ok) {
            membersTableBody.replaceChildren(textRow(detail.body.message || '載入成員失敗。'));
            return;
        }

        renderMembers(detail.body.data);
    }

    function textRow(text) {
        const tr = document.createElement('tr');
        const td = document.createElement('td');
        td.colSpan = 5;
        td.className = 'text-center text-muted py-3';
        td.textContent = text;
        tr.appendChild(td);
        return tr;
    }

    function cell(text) {
        const td = document.createElement('td');
        td.textContent = text;
        return td;
    }

    function renderMembers(detail) {
        if (!detail.members || detail.members.length === 0) {
            membersTableBody.replaceChildren(textRow('這一戶目前沒有成員，可以在下方加入。'));
            return;
        }

        const rows = detail.members.map(function (member) {
            const tr = document.createElement('tr');
            tr.appendChild(cell(member.userName + (member.isActive ? '' : '（已停用）')));
            tr.appendChild(cell(member.email || '—'));
            tr.appendChild(cell(member.phone || '—'));

            const roleCell = document.createElement('td');
            const badge = document.createElement('span');
            badge.className = 'portal-badge ' + (member.isHouseholdHead ? 'portal-badge-info' : 'portal-badge-success');
            badge.textContent = member.isHouseholdHead ? '戶長' : '成員';
            roleCell.appendChild(badge);
            tr.appendChild(roleCell);

            const actionCell = document.createElement('td');
            const actions = document.createElement('div');
            actions.className = 'd-flex flex-nowrap gap-2';   // 表格內按鈕排成一列，放不下時表格左右捲動
            if (!member.isHouseholdHead) {
                actions.appendChild(memberButton('設為戶長', 'btn-outline-primary', function () {
                    return api('POST', '/api/households/' + currentHouseholdId + '/head', { userId: member.userId });
                }));
            }
            actions.appendChild(memberButton('移出', 'btn-outline-danger', function () {
                if (!window.confirm('確定要把 ' + member.userName + ' 移出這一戶嗎？')) {
                    return null;
                }
                return api('DELETE', '/api/households/' + currentHouseholdId + '/members/' + member.userId);
            }));
            actionCell.appendChild(actions);
            tr.appendChild(actionCell);
            return tr;
        });

        membersTableBody.replaceChildren.apply(membersTableBody, rows);
    }

    function memberButton(text, style, send) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'btn btn-sm ' + style;
        button.textContent = text;
        button.addEventListener('click', async function () {
            const request = send();
            if (!request) {
                return;
            }

            button.disabled = true;
            const result = await request;
            button.disabled = false;
            handleMemberResult(result);
        });
        return button;
    }

    function handleMemberResult(result) {
        if (!result.ok) {
            showMessage(membersMessage, result.body.message || '操作失敗，請稍後再試。', true);
            return false;
        }

        membersChanged = true;
        showMessage(membersMessage, result.body.message || '已更新。', false);
        renderMembers(result.body.data);
        loadUnassignedAccounts();
        return true;
    }

    // 候選清單：尚未綁定戶別的帳號（最多 50 筆）。
    async function loadUnassignedAccounts() {
        const result = await api('GET', '/api/households/unassigned-accounts');
        const list = document.getElementById('unassignedAccounts');
        if (!result.ok) {
            list.replaceChildren();
            return;
        }

        list.replaceChildren.apply(list, result.body.data.map(function (account) {
            const option = document.createElement('option');
            option.value = account.userName;
            option.label = account.email ? account.userName + '（' + account.email + '）' : account.userName;
            return option;
        }));
    }

    document.getElementById('addMemberForm').addEventListener('submit', async function (event) {
        event.preventDefault();
        const input = document.getElementById('addMemberUserName');
        const submitButton = event.submitter || this.querySelector('button[type="submit"]');
        submitButton.disabled = true;
        const result = await api('POST', '/api/households/' + currentHouseholdId + '/members', { userName: input.value });
        submitButton.disabled = false;
        if (handleMemberResult(result)) {
            input.value = '';
        }
    });

    // 關閉成員視窗時，若有異動就重新整理列表（成員數、戶長欄位才會更新）。
    membersModalElement.addEventListener('hidden.bs.modal', function () {
        if (membersChanged) {
            reloadWithMessage('成員資料已更新。');
        }
    });
})();
