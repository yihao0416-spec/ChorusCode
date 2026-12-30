"""Load the real ES module graph and expose the UI fixture entry points."""

import re
from pathlib import Path
from urllib.parse import urlsplit


WEB = Path(__file__).resolve().parents[2] / 'src/AgentCollab.Server/wwwroot'


def install_module(page):
    def serve(route):
        name = urlsplit(route.request.url).path.lstrip('/')
        path = WEB / name
        if path.parent != WEB or not path.is_file():
            route.abort()
            return
        source = path.read_text(encoding='utf-8')
        if name == 'app.js':
            source = re.sub(r'\r?\ninit\(\);\s*$', '\n', source, count=1)
            source += '''
              Object.assign(window, {state, $, bindEvents, bindModalFocus, initCustomSelects,
                loadTeamIntoEditor, collectRoleSlotsFrom, renderHeroState, openCreateModal,
                applyTeamPreset, renderMembersPane, pendingMemberFields, applyPopupChoice,
                renderAttachmentStrips, selectConversation, loadStartup, renderTimeline,
                renderActiveConversation, refreshActiveConversation, openTeamsModal, loadPresets, getTerminalSession,
                runTerminalCommand, renderTerminalSession, renderMessageCard, openSummaryModal,
                showConfirmDialog, renderConversationLists, loadMessagePage, runCliInstallStream,
                collapsedWorkspaces, addWorkspaceToSidebar, removeWorkspaceFromSidebar, applyWorkspaceSelection,
                switchComposer, persistComposerSession,
                renderAgentSelects, getExecutableAgents, buildAgentModelOptionsHtml, renderAgentManagerList,
                switchSettingsTab, renderMembersPaneFromList, renderUpdateState, checkAppUpdates});
              Object.defineProperty(window, 'api', {get: () => api, set: fn => { api = fn; }});
              window.moduleReady = true;
            '''
        route.fulfill(content_type='text/javascript', body=source)

    page.route('http://chorus.fixture/*.js', serve)
    page.add_script_tag(type='module', url='http://chorus.fixture/app.js')
    page.wait_for_function('window.moduleReady === true', timeout=3000)
