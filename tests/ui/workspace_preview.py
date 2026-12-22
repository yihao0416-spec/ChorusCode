"""Exercise abbreviated file links, build alternatives and out-of-order preview responses."""
from playwright.sync_api import Page, expect, sync_playwright
from model_providers import install_fixture


def verify_workspace_preview(page: Page) -> None:
    install_fixture(page)
    page.evaluate(r"""async () => {
      window.api = async url => {
        if (!url.startsWith('/api/workspace/inspect?')) return {};
        const path = new URL(url, location.href).searchParams.get('path');
        if (path === 'first.js') await new Promise(resolve => { window.resumeFirst = resolve; });
        if (path === 'index-Abcd1234.js') {
          return {name: path, kind: 'missing', exists: false, fullPath: 'C:/fixture/' + path,
                  candidatePaths: ['C:/fixture/dist/assets/index-Efgh5678.js']};
        }
        return {name: path.split('/').pop(), kind: 'file', exists: true, viewerType: 'code',
                fullPath: path.startsWith('C:/') ? path : 'C:/fixture/src/' + path, textContent: path};
      };
      await selectConversation('fixture', false, {
        conversation: {id: 'fixture', kind: 'direct', title: '测试', workspacePath: 'C:/fixture'},
        members: [], tasks: [], checkpoints: [], pendingApprovals: [], running: false,
        messages: [{id: 1, senderType: 'agent', senderName: '测试', status: 'completed',
                    content: '`first.js` `README.txt` `index-Abcd1234.js`'}]
      });
    }""")
    links = page.locator('#timeline .ref-pill')
    code = page.locator('#previewFileViewport .code-txt')
    links.filter(has_text='first.js').click()
    links.filter(has_text='README.txt').click()
    expect(code).to_have_text('README.txt')
    page.evaluate('resumeFirst()')
    first = page.locator('.wb-tab').filter(has_text='first.js')
    expect(first).to_have_attribute('title', 'C:/fixture/src/first.js')
    expect(code).to_have_text('README.txt')
    first.click()
    expect(code).to_have_text('first.js')

    links.filter(has_text='index-Abcd1234.js').click()
    expect(page.locator('#btnPreviewOpenExternal')).to_be_disabled()
    choice = page.locator('#previewFileViewport .preview-match')
    expect(choice).to_have_count(1)
    choice.click()
    expect(code).to_have_text('C:/fixture/dist/assets/index-Efgh5678.js')
    expect(page.locator('#btnPreviewReveal')).to_be_enabled()
    expect(page.locator('.wb-tab').filter(has_text='index-Abcd1234.js')).to_have_count(0)


if __name__ == '__main__':
    with sync_playwright() as pw:
        browser = pw.chromium.launch(channel='msedge', headless=True)
        try:
            verify_workspace_preview(browser.new_page())
            print('PASS file preview tabs and build asset selection')
        finally:
            browser.close()
