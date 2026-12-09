// CSRF 防護：讓本頁所有「會改資料」的 jQuery AJAX（POST / PUT / DELETE）自動帶上防偽 token。
// token 由 Views/Shared/_CsrfSetup.cshtml 放在 <meta name="csrf-token">；伺服器端驗證見 Services/CsrfProtection.cs。
// 只對同站請求加上，避免把 token 送到其他網站。
(function ($) {
    var meta = document.querySelector('meta[name="csrf-token"]');
    if (!$ || !meta) {
        return;
    }

    var token = meta.getAttribute('content');
    $.ajaxPrefilter(function (options, originalOptions, xhr) {
        var method = (options.type || options.method || 'GET').toUpperCase();
        if (!options.crossDomain && ['GET', 'HEAD', 'OPTIONS'].indexOf(method) === -1) {
            xhr.setRequestHeader('RequestVerificationToken', token);
        }
    });
})(window.jQuery);
