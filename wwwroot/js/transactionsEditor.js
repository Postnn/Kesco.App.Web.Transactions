window.transactionsEditor = {
    pendingInput(root, expected) {
        if (!root) return false;
        for (const field of root.querySelectorAll('[data-finop-field]')) {
            const key = field.getAttribute('data-finop-field');
            if (!key || !Object.prototype.hasOwnProperty.call(expected, key)) continue;
            const input = field.querySelector('input,textarea');
            if (input && input.value !== expected[key]) return true;
        }
        return false;
    },
    async refreshParent(registrationId) {
        const opener = window.opener;
        if (!opener) return null;
        if (opener.closed || !opener.clayFormWindow?.refreshOpenedChild) return false;
        return await opener.clayFormWindow.refreshOpenedChild(window, registrationId);
    },
    close(fallback) {
        if (window.opener && !window.opener.closed) {
            window.close();
            setTimeout(() => { if (!window.closed) location.assign(fallback); }, 100);
        } else {
            location.assign(fallback);
        }
    }
};
