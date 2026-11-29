// The console's help (spec 2026-11-29-1617): F1 or ? opens the help drawer, links inside the drawer's manual text stay
// in the drawer, and the manual page scrolls to a section.
window.bdfuHelp = {
    listen(dotnet) {
        if (window.bdfuHelpListening) {
            return;
        }
        window.bdfuHelpListening = true;
        document.addEventListener('keydown', e => {
            const t = e.target;
            const typing = t && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName));
            if (e.key === 'F1' || (e.key === '?' && !typing && !e.ctrlKey && !e.metaKey && !e.altKey)) {
                e.preventDefault();
                dotnet.invokeMethodAsync('ToggleHelp');
            }
        });
        document.addEventListener('click', e => {
            const a = e.target && e.target.closest ? e.target.closest('.help-drawer .manual a[href^="/help"]') : null;
            if (!a || e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) {
                return;
            }
            e.preventDefault();
            e.stopPropagation();
            dotnet.invokeMethodAsync('ShowHelpSection', a.getAttribute('href'));
        }, true);
    },
    scrollTo(id) {
        const element = id ? document.getElementById(id) : null;
        if (element) {
            element.scrollIntoView({ block: 'start' });
        }
    },
};
