"""Generate the branded TSF source tree from the pinned upstream checkout."""

import argparse
import re
import shutil
import subprocess
from html import escape
from io import BytesIO
from pathlib import Path
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]
WEASEL_REVISION = '9cc96e20dc71b80876b12f689bb5863c76c2a7ed'


def replace(path, before, after, expected=1):
    source = path.read_text(encoding='utf-8-sig')
    if source.count(before) != expected:
        raise RuntimeError(f'{path.name}: expected {expected} occurrences of {before[:100]!r}')
    path.write_text(source.replace(before, after), encoding='utf-8')


def replace_pattern(path, pattern, after):
    source = path.read_text(encoding='utf-8-sig')
    source, count = re.subn(pattern, after if callable(after) else lambda _: after, source)
    if count != 1:
        raise RuntimeError(f'{path.name}: expected one match for {pattern!r}')
    path.write_text(source, encoding='utf-8')


def add_passive_predictions(source, native):
    tsf = source / 'WeaselTSF'
    # TSF translates both digit rows into Rime key events. Preserve the Windows
    # modifier too, so a shell shortcut cannot arrive as a plain candidate number.
    replace(tsf / 'KeyEvent.cpp', '  if (kinfo.isKeyUp)', '''  if (((keyState[VK_LWIN] | keyState[VK_RWIN]) & KEY_DOWN) != 0)
    result.mask |= ibus::SUPER_MASK;

  if (kinfo.isKeyUp)''')
    handler = source / 'RimeWithWeasel/RimeWithWeasel.cpp'
    ipc = source / 'include/WeaselIPC.h'
    client = source / 'WeaselIPC/WeaselClientImpl.cpp'
    # Keep the existing IPC command and mark a passive-only dismissal in its unused wParam.
    for path in (ipc, source / 'WeaselIPC/WeaselClientImpl.h'):
        replace(path, 'bool ClearComposition();', 'bool ClearComposition(bool predictionOnly = false);')
    replace(ipc, 'void ClearComposition(DWORD session_id)', 'void ClearComposition(DWORD session_id, bool predictionOnly)')
    replace(source / 'include/RimeWithWeasel.h', 'void ClearComposition(WeaselSessionId ipc_id)',
            'void ClearComposition(WeaselSessionId ipc_id, bool predictionOnly)')
    replace(client, '::ClearComposition() {', '::ClearComposition(bool predictionOnly) {', expected=2)
    replace(client, 'm_pImpl->ClearComposition()', 'm_pImpl->ClearComposition(predictionOnly)')
    replace(client, 'WEASEL_IPC_CLEAR_COMPOSITION, 0,', 'WEASEL_IPC_CLEAR_COMPOSITION, predictionOnly,')
    replace(source / 'WeaselIPCServer/WeaselServerImpl.cpp', 'm_pRequestHandler->ClearComposition(lParam)',
            'm_pRequestHandler->ClearComposition(lParam, wParam != 0)')
    replace(handler, '::ClearComposition(WeaselSessionId ipc_id)', '::ClearComposition(WeaselSessionId ipc_id, bool predictionOnly)')
    replace(handler, '  rime_api->clear_composition(to_session_id(ipc_id));', '''  const auto session = to_session_id(ipc_id);
  if (predictionOnly)
    rime_api->set_option(session, "link_dismiss_prediction", !rime_api->get_option(session, "link_dismiss_prediction"));
  else
    rime_api->clear_composition(session);''')
    replace(handler, '    if (ctx.menu.num_candidates) {\n      CandidateInfo cinfo;', '''    if (is_composing && ctx.menu.num_candidates && ctx.composition.length == 0) {
      messages.push_back("config.post_commit_prediction=1\\n");
    }
    if (is_composing && ctx.menu.num_candidates && LinkCanEditPredictions(session_id) &&
        (ctx.composition.length != 0 ? LinkCanEditSpelling(session_id) : rime_api->get_option(session_id, "prediction"))) {
        auto& revision = session_status.predictionRevision;
        if (++revision == 0) ++revision;
        messages.push_back("config.prediction_revision=" + std::to_string(revision) + "\\n");
    }
    if (ctx.menu.num_candidates) {
      CandidateInfo cinfo;''')
    replace(source / 'include/WeaselIPCData.h', 'Config() : inline_preedit(false) {}',
            'bool post_commit_prediction = false;\n  unsigned short prediction_revision = 0;\n  Config() : inline_preedit(false) {}')
    replace(source / 'include/WeaselIPCData.h', 'void reset() { inline_preedit = false; }',
            'void reset() { inline_preedit = false; post_commit_prediction = false; prediction_revision = 0; }')
    replace(source / 'WeaselIPC/Configurator.cpp', '  if (key[1] == L"inline_preedit") {',
            '  if (!m_pTarget->p_config) return;\n  if (key[1] == L"post_commit_prediction")\n'
            '    m_pTarget->p_config->post_commit_prediction = bool_value;\n'
            '  if (key[1] == L"prediction_revision")\n'
            '    m_pTarget->p_config->prediction_revision = static_cast<unsigned short>(_wtoi(value.c_str()));\n'
            '  if (key[1] == L"inline_preedit") {')
    # Append commands so a DLL already loaded in another app keeps its original wire protocol.
    server_impl = source / 'WeaselIPCServer/WeaselServerImpl.cpp'
    replace(ipc, '  WEASEL_IPC_LAST_COMMAND', '  LINK_IPC_QUERY_PICK_API,\n  LINK_IPC_PICK_AND_RESPOND,\n  LINK_IPC_EDIT_PREDICTION,\n  WEASEL_IPC_LAST_COMMAND')
    replace(server_impl, '  PIPE_MSG_HANDLE(WEASEL_IPC_ECHO, OnEcho)', '''  case LINK_IPC_QUERY_PICK_API: _result = 1; break;
  PIPE_MSG_HANDLE(LINK_IPC_PICK_AND_RESPOND, OnSelectCandidateOnCurrentPage);
  PIPE_MSG_HANDLE(LINK_IPC_EDIT_PREDICTION, OnSelectCandidateOnCurrentPage);
  PIPE_MSG_HANDLE(WEASEL_IPC_ECHO, OnEcho)''')
    replace(source / 'WeaselIPC/WeaselClientImpl.h', '  UINT session_id;',
            '  bool directPickSupported = false;\n  UINT session_id;')
    replace(client, '  _WriteClientInfo();', '  directPickSupported = _SendMessage(LINK_IPC_QUERY_PICK_API, 0, 0) == 1;\n  _WriteClientInfo();')
    replace_pattern(client, r'(?ms)^bool ClientImpl::SelectCandidateOnCurrentPage\(size_t index\) \{.*?^}', '''bool ClientImpl::SelectCandidateOnCurrentPage(size_t index) {
  if (!_Active() || index >= MAXDWORD) return false;
  if (directPickSupported)
    return _SendMessage(LINK_IPC_PICK_AND_RESPOND, static_cast<DWORD>(index), session_id) == 1;
  // An older server leaves the commit pending. Its highlight RPC always responds,
  // but the engine rejects MAXDWORD before applying any highlight to the menu.
  _SendMessage(WEASEL_IPC_SELECT_CANDIDATE_ON_CURRENT_PAGE, static_cast<DWORD>(index), session_id);
  _SendMessage(WEASEL_IPC_HIGHLIGHT_CANDIDATE_ON_CURRENT_PAGE, MAXDWORD, session_id);
  return true;
}''')
    # Deliver the selected word and its new candidates in one IPC response.
    # No synthetic keyboard input is needed to refresh the document or the UI.
    replace(ipc, 'void SelectCandidateOnCurrentPage(size_t index, DWORD session_id) {}',
            'bool SelectCandidateOnCurrentPage(size_t index, DWORD session_id, EatLine eat) { return false; }')
    replace_pattern(source / 'include/RimeWithWeasel.h',
                    r'void SelectCandidateOnCurrentPage\(size_t index,\s*WeaselSessionId ipc_id\);',
                    'bool SelectCandidateOnCurrentPage(size_t index, WeaselSessionId ipc_id, EatLine eat);')
    replace_pattern(handler, r'(?ms)^void RimeWithWeaselHandler::SelectCandidateOnCurrentPage\(.*?^}', '''bool RimeWithWeaselHandler::SelectCandidateOnCurrentPage(
    size_t index, WeaselSessionId ipc_id, EatLine eat) {
  if (m_disabled || !rime_api->select_candidate_on_current_page(to_session_id(ipc_id), index))
    return false;
  if (eat) {
    _Respond(ipc_id, eat);
    _UpdateUI(ipc_id);
  } else {
    get_session_status(ipc_id).pendingLegacyPick = true;
  }
  return true;
}''')
    replace(source / 'WeaselIPCServer/WeaselServerImpl.cpp',
            '  if (m_pRequestHandler)\n    m_pRequestHandler->SelectCandidateOnCurrentPage(wParam, lParam);\n  return 0;',
            '''  if (!m_pRequestHandler) return 0;
  if (uMsg == WEASEL_IPC_SELECT_CANDIDATE_ON_CURRENT_PAGE) {
    m_pRequestHandler->SelectCandidateOnCurrentPage(wParam, lParam, nullptr);
    return 0;
  }
  auto eat = [this](std::wstring& msg) { *channel << msg; return true; };
  if (uMsg == LINK_IPC_EDIT_PREDICTION)
    return m_pRequestHandler->EditPrediction(wParam, lParam, eat);
  return m_pRequestHandler->SelectCandidateOnCurrentPage(wParam, lParam, eat);''')
    replace(source / 'include/RimeWithWeasel.h', '  bool __synced;',
            '  bool pendingLegacyPick = false;\n  WORD predictionRevision = 0;\n  bool __synced;')
    add_prediction_menu(source, native)
    replace(handler, '  Bool handled = rime_api->process_key(session_id, keyEvent.keycode,',
            '''  auto& state = get_session_status(ipc_id);
  const bool refresh = state.pendingLegacyPick && keyEvent.keycode == ibus::Select && keyEvent.mask == 0;
  state.pendingLegacyPick = false;
  const bool plainReturn = (keyEvent.keycode == ibus::Return || keyEvent.keycode == ibus::KP_Enter) &&
      !(keyEvent.mask & (ibus::SHIFT_MASK | ibus::CONTROL_MASK | ibus::ALT_MASK | ibus::SUPER_MASK));
  Bool handled = refresh || rime_api->process_key(session_id, plainReturn ? ibus::Return : keyEvent.keycode,''')
    replace(handler, '  // vim_mode when keydown only', '''  // Return finishes this interaction. A committed word can create a new
  // prediction during process_key; discard that menu before reporting the result to TSF.
  if (plainReturn && !(keyEvent.mask & ibus::RELEASE_MASK)) {
    rime_api->set_option(session_id, "link_dismiss_prediction",
                         !rime_api->get_option(session_id, "link_dismiss_prediction"));
  }
  // vim_mode when keydown only''')
    shutil.copyfile(native / 'CandidatePick.h', tsf / 'CandidatePick.h')
    replace_pattern(tsf / 'CandidateList.cpp', r'(?ms)^void WeaselTSF::_SelectCandidateOnCurrentPage\(.*?^}',
                    '#include "CandidatePick.h"')
    shutil.copyfile(native / 'PredictionView.h', tsf / 'PredictionView.h')
    replace(tsf / 'WeaselTSF.h', '  /* ui callback functions private */', '''  friend class LinkCandidatePick;
  com_ptr<ITfContext> _linkPredictionContext;
  com_ptr<ITfRange> _linkPredictionAnchor;
  HWND _linkPredictionWindow = nullptr;
  HWND _linkPredictionWatcher = nullptr;
  HWND _linkPredictionPanel = nullptr;
  HWND _linkEditPanel = nullptr;
  WORD _linkPredictionRevision = 0;
  int _linkRightPressed = -1;
  bool _linkMenuOpen = false;
  ULONGLONG _linkPointerDeadline = 0;
  bool _CanEditPrediction(WORD revision);
  void _OpenPredictionMenu(size_t index, POINT position);
  static LRESULT CALLBACK _LinkPanelMessage(HWND, UINT, WPARAM, LPARAM, UINT_PTR, DWORD_PTR);
  POINT _linkPredictionCursor{};
  UINT_PTR _linkPredictionTimer = 0;
  static LRESULT CALLBACK _LinkPointerMessage(HWND, UINT, WPARAM, LPARAM, UINT_PTR, DWORD_PTR);
  void _StartLinkPrediction(TfEditCookie ec);
  void _EndLinkPrediction(bool notifyEngine);
  void _CheckPredictionCaret(ITfContext* context, TfEditCookie ec);
  static LRESULT CALLBACK _LinkEditorMessage(HWND, UINT, WPARAM, LPARAM, UINT_PTR, DWORD_PTR);
  /* ui callback functions private */''')
    edit = tsf / 'EditSession.cpp'
    replace(edit, '#include "EnglishCorrection.h"', '#include "EnglishCorrection.h"\n#include "PredictionView.h"')
    replace(edit, '    if (!commit.empty()) {',
            '    if (!config.post_commit_prediction || !commit.empty() || _linkPredictionContext.p != _pEditSessionContext.p)\n'
            '      _EndLinkPrediction(false);\n    if (!commit.empty()) {')
    replace_pattern(edit, r'(?ms)^      if \(!_IsComposing\(\)\) \{.*?^      _EndComposition\(_pEditSessionContext, false\);',
                    '''      if (_IsComposing() || !LinkInsertAtCaret(_pEditSessionContext, ec, commit)) {
        if (!_IsComposing())
          _StartComposition(_pEditSessionContext, _fCUASWorkaroundEnabled && !config.inline_preedit);
        _InsertText(_pEditSessionContext, commit);
        _EndComposition(_pEditSessionContext, false);
      }''')
    replace(edit, '    if (_status.composing && !_IsComposing()) {',
            '    if (config.post_commit_prediction) {\n'
            '      if (_linkDismissBeforeTyping) {\n'
            '        _status.composing = false;\n        _HideUI();\n        return TRUE;\n      }\n'
            '      _linkRightPressed = -1;\n      _linkPredictionRevision = config.prediction_revision;\n'
            '      _StartLinkPrediction(ec);\n'
            '    } else if (_status.composing && !_IsComposing()) {')
    replace(edit, '    if (_IsComposing() && config.inline_preedit)', '''    if (!config.post_commit_prediction) {
      _linkPredictionRevision = config.prediction_revision;
      _linkRightPressed = -1;
      if (_linkPredictionRevision && _IsComposing() && !_linkEditPanel) {
        HWND panel = _cand->PanelWindow();
        if (panel && SetWindowSubclass(panel, _LinkPanelMessage, 1, reinterpret_cast<DWORD_PTR>(this)))
          _linkEditPanel = panel;
      }
    }
    if (!config.post_commit_prediction && _IsComposing() && config.inline_preedit)''')
    replace(tsf / 'CandidateList.cpp', '#include "stdafx.h"', '#include "stdafx.h"\n#include <commctrl.h>')
    replace(tsf / 'CandidateList.cpp', 'void WeaselTSF::_EndUI() {', '''void WeaselTSF::_EndUI() {
  if (_linkEditPanel) {
    RemoveWindowSubclass(_linkEditPanel, _LinkPanelMessage, 1);
    _linkEditPanel = nullptr;
  }''')
    replace(tsf / 'Composition.cpp', '  _cand->EndUI();', '  _EndUI();')
    replace(tsf / 'TextEditSink.cpp', '      fSelectionChanged) {',
            '      fSelectionChanged) {\n    _CheckPredictionCaret(pContext, ecReadOnly);')
    replace(tsf / 'ThreadMgrEventSink.cpp', 'if (pDocMgrFocus != pDocMgrPrevFocus) _linkFocusedContext.Release();',
            'if (pDocMgrFocus != pDocMgrPrevFocus) {\n    _EndLinkPrediction(true);\n    _linkFocusedContext.Release();\n  }')
    replace(tsf / 'Composition.cpp', 'void WeaselTSF::_AbortComposition(bool clear) {',
            'void WeaselTSF::_AbortComposition(bool clear) {\n  _EndLinkPrediction(true);')
    replace(tsf / 'WeaselTSF.cpp', 'STDAPI WeaselTSF::Deactivate() {',
            'STDAPI WeaselTSF::Deactivate() {\n  _EndLinkPrediction(true);')
    replace(tsf / 'WeaselTSF.cpp', '    _DeleteCandidateList();',
            '    _EndLinkPrediction(true);\n    _DeleteCandidateList();')


def add_prediction_menu(source, native):
    # A revision binds a candidate edit to the active menu on both sides of IPC.
    ipc = source / 'include/WeaselIPC.h'
    replace(ipc, 'struct PipeMessage {', '''enum LinkPredictionAction {
  LinkPinPrediction = 1, LinkPromotePrediction, LinkDemotePrediction, LinkDeletePrediction,
  LinkUndoPrediction
};

struct PipeMessage {''')
    replace(ipc, '  virtual bool ChangePage(', '''  virtual bool EditPrediction(DWORD request, DWORD session_id, EatLine eat) { return false; }
  virtual bool ChangePage(''')
    replace(source / 'include/RimeWithWeasel.h', '  virtual bool ChangePage(',
            '  bool EditPrediction(DWORD request, WeaselSessionId ipc_id, EatLine eat) override;\n  virtual bool ChangePage(')
    for path in (ipc, source / 'WeaselIPC/WeaselClientImpl.h'):
        replace(path, '  bool ChangePage(bool backward);',
                '  bool EditPrediction(DWORD request);\n  bool ChangePage(bool backward);')
    replace(source / 'WeaselIPC/WeaselClientImpl.cpp', 'bool ClientImpl::ChangePage(bool backward) {', '''bool Client::EditPrediction(DWORD request) {
  return m_pImpl->EditPrediction(request);
}

bool ClientImpl::EditPrediction(DWORD request) {
  return _Active() && _SendMessage(LINK_IPC_EDIT_PREDICTION, request, session_id) == 1;
}

bool ClientImpl::ChangePage(bool backward) {''')
    shutil.copyfile(native / 'PredictionAction.h', source / 'RimeWithWeasel/PredictionAction.h')
    replace(source / 'RimeWithWeasel/RimeWithWeasel.cpp', 'static RimeApi* rime_api;',
            'static RimeApi* rime_api;\n#include "PredictionAction.h"')
    # Hit-test the real Weasel layout, including DPI and reversed vertical lists.
    # Only the passive popup is subclassed. Leave the ordinary panel handlers alone.
    replace(source / 'WeaselUI/WeaselPanel.h', '  void RedrawWindow();', '''  void RedrawWindow();
  int CandidateAt(POINT point) {
    if (!m_layout || hide_candidates) return -1;
    for (int i = 0; i < m_candidateCount && i < MAX_CANDIDATES_COUNT; ++i) {
      CRect rect = m_layout->GetCandidateRect(i);
      if (m_istorepos) rect.OffsetRect(0, m_offsetys[i]);
      rect.InflateRect(DPI_SCALE(m_style.hilite_padding_x), DPI_SCALE(m_style.hilite_padding_y));
      if (rect.PtInRect(point)) return i;
    }
    return -1;
  }''')
    replace(source / 'include/WeaselUI.h', '  bool GetIsReposition();',
            '  HWND PanelWindow();\n  int CandidateAt(POINT point);\n  bool GetIsReposition();')
    replace(source / 'WeaselUI/WeaselUI.cpp', 'bool UI::GetIsReposition() {', '''HWND UI::PanelWindow() {
  return pimpl_ ? pimpl_->panel.m_hWnd : nullptr;
}
int UI::CandidateAt(POINT point) {
  return pimpl_ ? pimpl_->panel.CandidateAt(point) : -1;
}

bool UI::GetIsReposition() {''')
    replace(source / 'WeaselTSF/CandidateList.h', '  bool GetIsReposition() {', '''  HWND PanelWindow() { return _ui->PanelWindow(); }
  int CandidateAt(POINT point) { return _ui->CandidateAt(point); }
  const weasel::CandidateInfo& CurrentPage() { return _ui->ctx().cinfo; }
  bool GetIsReposition() {''')
    shutil.copyfile(native / 'PredictionMenu.h', source / 'WeaselTSF/PredictionMenu.h')


def bypass_editor_shortcuts(source):
    tsf = source / 'WeaselTSF'
    events = tsf / 'KeyEventSink.cpp'
    replace(tsf / 'WeaselTSF.h', '  UINT_PTR _linkPredictionTimer = 0;', '''  UINT_PTR _linkPredictionTimer = 0;
  bool _linkDismissBeforeTyping = false;
  bool _linkShortcutDown[26]{};
  bool _linkSystemKey[256]{};
  static bool _LinkSystemInput();
  void _QueueLinkDismiss();
  bool _PassEditorShortcut(WPARAM key, BOOL* eaten, bool up = false);''')
    replace(events, 'static weasel::KeyEvent prevKeyEvent;', '''bool WeaselTSF::_PassEditorShortcut(WPARAM key, BOOL* eaten, bool up) {
  // The menu can take focus between X-down and X-up. Do not send either
  // half of a Windows chord (or the Windows key itself) to the engine.
  const bool system = key == VK_LWIN || key == VK_RWIN ||
      (key < 256 && up && _linkSystemKey[key]) || _linkMenuOpen || _LinkSystemInput();
  if (key < 256 && !up) _linkSystemKey[key] = system;
  if (system) {
    if (_linkPredictionContext && (!_linkMenuOpen || key == VK_LWIN || key == VK_RWIN))
      _QueueLinkDismiss();
    _fTestKeyDownPending = _fTestKeyUpPending = FALSE;
    *eaten = FALSE;
    return true;
  }
  // A release may arrive after Ctrl is already up. Keep both TSF test
  // and delivery callbacks on the same path until the next key down.
  const bool letter = key >= 'A' && key <= 'Z';
  const bool held = letter && up && _linkShortcutDown[key - 'A'];
  if (letter && !up) _linkShortcutDown[key - 'A'] = false;
  const bool enter = key == VK_RETURN && !(GetKeyState(VK_CONTROL) & 0x8000) &&
      !(GetKeyState(VK_MENU) & 0x8000) && !(GetKeyState(VK_SHIFT) & 0x8000) &&
      !((GetKeyState(VK_LWIN) | GetKeyState(VK_RWIN)) & 0x8000);
  if (enter && (_IsComposing() || _fTestKeyDownPending || _fTestKeyUpPending)) return false;
  if (!held && !enter && key != VK_CONTROL && key != VK_LCONTROL && key != VK_RCONTROL &&
      (!(GetKeyState(VK_CONTROL) & 0x8000) || (GetKeyState(VK_MENU) & 0x8000) ||
       (key != 'X' && key != 'C' && key != 'V' && key != 'A' && key != 'Z' && key != 'Y')))
    return false;
  if (letter && !up) _linkShortcutDown[key - 'A'] = true;
  if (letter && _linkPredictionContext) _QueueLinkDismiss();
  if (enter) {
    _EndLinkPrediction(false);
    _status.composing = false;
    _linkDismissBeforeTyping = true;
  }
  _fTestKeyDownPending = _fTestKeyUpPending = FALSE;
  *eaten = FALSE;
  return true;
}

static weasel::KeyEvent prevKeyEvent;''')
    for name in ('OnTestKeyDown', 'OnKeyDown', 'OnTestKeyUp', 'OnKeyUp'):
        replace_pattern(events, rf'(?s)(STDAPI WeaselTSF::{name}\(ITfContext\* pContext,.*?BOOL\* pfEaten\) \{{)',
                        lambda match: match[0] + '\n  if (_PassEditorShortcut(wParam, pfEaten, ' + ('true' if name.endswith('Up') else 'false') + ')) return S_OK;')
    replace(events, '  const HWND focus = GetFocus();', '''  if (_linkDismissBeforeTyping) {
    _EndLinkPrediction(false);
    _linkDismissBeforeTyping = false;
    m_client.ClearComposition(true);
  }
  const HWND focus = GetFocus();''')
    replace(tsf / 'Composition.cpp', '  _EndLinkPrediction(true);\n  m_client.ClearComposition();',
            '  _EndLinkPrediction(true);\n  _linkDismissBeforeTyping = false;\n  m_client.ClearComposition();')
    replace(source / 'WeaselIPC/PipeChannel.cpp', '''  while (_Invalid(pipe = _TryConnect()))
    ::WaitNamedPipe(name, 500);''', '''  const auto deadline = GetTickCount64() + 100;
  while (_Invalid(pipe = _TryConnect())) {
    const auto now = GetTickCount64();
    if (now >= deadline) _ThrowCode(ERROR_SEM_TIMEOUT);
    if (!::WaitNamedPipe(name, static_cast<DWORD>(deadline - now))) _ThrowLastError;
  }''')


    bound_pipe_io(source, ROOT / 'windows/Native')


def streamline_input_ipc(source):
    ipc = source / 'include/WeaselIPC.h'
    client = source / 'WeaselIPC/WeaselClientImpl.cpp'
    client_header = source / 'WeaselIPC/WeaselClientImpl.h'
    tsf = source / 'WeaselTSF/WeaselTSF.cpp'
    server = source / 'WeaselIPCServer/WeaselServerImpl.cpp'
    for path in (ipc, client_header):
        replace(path, '  bool Echo();', '  bool Echo();\n  bool SessionReady();')
    replace(client, 'bool ClientImpl::Echo() {', '''bool Client::SessionReady() {
  return m_pImpl->SessionReady();
}

bool ClientImpl::SessionReady() {
  // Older servers cannot distinguish a stale session from a passed-through key.
  return _Active() && (checkedKeySupported || Echo());
}

bool ClientImpl::Echo() {''')
    replace(client_header, '  bool directPickSupported = false;',
            '  bool directPickSupported = false;\n  bool checkedKeySupported = false;')
    replace(client, '  directPickSupported = _SendMessage(LINK_IPC_QUERY_PICK_API, 0, 0) == 1;',
            '''  const auto capabilities = _SendMessage(LINK_IPC_QUERY_PICK_API, 0, 0);
  directPickSupported = capabilities >= 1;
  checkedKeySupported = capabilities >= 2;''')
    replace(ipc, '  LINK_IPC_EDIT_PREDICTION,', '  LINK_IPC_EDIT_PREDICTION,\n  LINK_IPC_CHECKED_KEY,')
    replace(server, 'case LINK_IPC_QUERY_PICK_API: _result = 1; break;',
            'case LINK_IPC_QUERY_PICK_API: _result = 2; break;')
    replace(server, '  PIPE_MSG_HANDLE(WEASEL_IPC_ECHO, OnEcho)',
            '  PIPE_MSG_HANDLE(LINK_IPC_CHECKED_KEY, OnKeyEvent)\n  PIPE_MSG_HANDLE(WEASEL_IPC_ECHO, OnEcho)')
    replace(server, '  return m_pRequestHandler->ProcessKeyEvent(KeyEvent(wParam), lParam, eat);',
            '''  if (uMsg == LINK_IPC_CHECKED_KEY && !m_pRequestHandler->FindSession(lParam))
    return 2;
  return m_pRequestHandler->ProcessKeyEvent(KeyEvent(wParam), lParam, eat);''')
    replace(client, '_SendMessage(WEASEL_IPC_PROCESS_KEY_EVENT, keyEvent, session_id);',
            '''_SendMessage(checkedKeySupported ? LINK_IPC_CHECKED_KEY : WEASEL_IPC_PROCESS_KEY_EVENT,
                   keyEvent, session_id);
  if (checkedKeySupported && ret == 2) {
    session_id = 0;
    return false;
  }''')
    # Keep the end-to-end deadline for current and legacy key requests.
    replace(client, 'Msg == WEASEL_IPC_PROCESS_KEY_EVENT && firstKey_',
            '(Msg == WEASEL_IPC_PROCESS_KEY_EVENT || Msg == LINK_IPC_CHECKED_KEY) && firstKey_')
    replace(tsf, '''  if (m_client.Echo()) {
    m_client.ProcessKeyEvent(0);
    weasel::ResponseParser parser(NULL, NULL, &_status, NULL, &_cand->style());
    bool ok = m_client.GetResponseData(std::ref(parser));
    if (ok)
      _UpdateLanguageBar(_status);
  }''', '  _UpdateLanguageBar(_status);')
    events = source / 'WeaselTSF/KeyEventSink.cpp'
    replace(events, '''  if (fForeground)
    m_client.FocusIn();
  else {
    m_client.FocusOut();
    _AbortComposition();
  }''', '''  // The first real key supplies the correct editor privacy state.
  if (!fForeground && (_IsComposing() || _linkPredictionContext || _status.composing)) {
    m_client.FocusOut();
    _AbortComposition();
  }''')


def bound_pipe_io(source, native):
    cpp = source / 'WeaselIPC/PipeChannel.cpp'
    header = source / 'include/PipeChannel.h'
    shutil.copyfile(native / 'PipeDeadline.h', cpp.parent / 'PipeDeadline.h')
    replace(cpp, '#include <PipeChannel.h>', '#include <PipeChannel.h>\n#include "PipeDeadline.h"')
    replace(cpp, 'OPEN_EXISTING, 0, NULL', 'OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL')
    replace(cpp, '''  if (!SetNamedPipeHandleState(pipe, &mode, NULL, NULL)) {
    _ThrowLastError;
  }''', '''  if (!SetNamedPipeHandleState(pipe, &mode, NULL, NULL)) {
    const DWORD error = GetLastError();
    CloseHandle(pipe);
    throw error;
  }''')
    replace(cpp, '::WriteFile(pipe, b, s, &lwritten, NULL)', 'LinkTransfer(pipe, true, b, static_cast<DWORD>(s), &lwritten, deadline_)')
    replace(cpp, '  ::FlushFileBuffers(pipe);', '')
    for dest, size in [('msg', 'rec_len'), ('buffer.get()', 'buff_size')]:
        replace(cpp, f'::ReadFile(pipe, {dest}, {size}, &lread, NULL)',
                f'LinkTransfer(pipe, false, {dest}, static_cast<DWORD>({size}), &lread, deadline_)')
    replace(header, 'Transact(Msg& msg)', 'Transact(Msg& msg, DWORD timeoutMs)')
    replace(source / 'WeaselIPC/WeaselClientImpl.h', '  UINT session_id;',
            '  bool firstKey_ = true;\n  UINT session_id;')
    replace(source / 'WeaselIPC/WeaselClientImpl.cpp', '    return channel.Transact(req);', '''    // Session initialization and lazy dictionary loading can take much
    // longer than steady-state keystrokes, particularly after installation.
    DWORD budget = 250;
    if (Msg == WEASEL_IPC_START_SESSION) {
      firstKey_ = true;
      budget = 450;
    } else if (Msg == WEASEL_IPC_PROCESS_KEY_EVENT && firstKey_) {
      firstKey_ = false;
      budget = 350;
    } else if (Msg == WEASEL_IPC_END_MAINTENANCE || Msg == WEASEL_IPC_START_MAINTENANCE) {
      budget = 3000;
    }
    return channel.Transact(req, budget);''')
    replace(header, '  HANDLE hpipe;', '  HANDLE hpipe;\n  ULONGLONG deadline_ = 0, retryAfter_ = 0;')
    replace(cpp, 'bool PipeChannelBase::_Ensure() {', '''bool PipeChannelBase::_Ensure() {
  if (GetTickCount64() < retryAfter_) return false;''')
    replace(header, '''    _Ensure();
    _Send(hpipe, msg);
    return _ReceiveResponse();''', '''    if (!_Ensure()) {
      ClearBufferStream();
      return {};
    }
    deadline_ = GetTickCount64() + timeoutMs;
    try {
      _Send(hpipe, msg);
      return _ReceiveResponse();
    } catch (DWORD error) {
      ClearBufferStream();
      _FinalizePipe(hpipe);
      if (error == ERROR_SEM_TIMEOUT) retryAfter_ = GetTickCount64() + 1000;
      throw;
    }''')
    replace(header, '''    try {
      _WritePipe(pipe, data_sz, pbuff);
    } catch (...) {
      _Reconnect();
      _WritePipe(pipe, data_sz, pbuff);
    }''', '    _WritePipe(pipe, data_sz, pbuff);')


def write_overlay(source, version, boost):
    native = ROOT / 'windows/Native'
    for name, destination in (
        ('Register.cpp', 'WeaselTSF/Register.cpp'),
        ('ServerApp.cpp', 'WeaselServer/WeaselServerApp.cpp'),
        ('Deployer.cpp', 'WeaselDeployer/WeaselDeployer.cpp'),
    ):
        shutil.copyfile(native / name, source / destination)
    shutil.copyfile(ROOT / 'windows/Link/ShuangpinLink.ico', source / 'resource/weasel.ico')
    for name in ('en', 'zh', 'full', 'half', 'reload'):
        shutil.copyfile(native / 'icons' / f'{name}.ico', source / 'resource' / f'{name}.ico')

    properties = (source / 'weasel.props.template').read_text(encoding='utf-8')
    major, minor, patch = version.split('.')
    fields = dict(BOOST_ROOT=boost, PLATFORM_TOOLSET='v143', VERSION_MAJOR=major,
                  VERSION_MINOR=minor, VERSION_PATCH=patch, PRODUCT_VERSION=f'{version}.0',
                  FILE_VERSION=f'{version}.0')
    for key, value in fields.items():
        properties = properties.replace(f'${key}', escape(str(value)))
    (source / 'weasel.props').write_text(properties, encoding='utf-8')

    style = source / 'output/data/weasel.yaml'
    replace(style, '# Weasel settings', '# 双拼互联候选窗配置')
    replace_pattern(style, r'(?ms)^app_options:\n.*?(?=^show_notifications:)', '')

    constants = source / 'include/WeaselConstants.h'
    replace(constants, '"Weasel"', '"ShuangpinLink"')
    replace(constants, r'Software\\Rime\\Weasel', r'Software\\ShuangpinLink\\IME')
    replace(constants, r'Software\\Rime"', r'Software\\ShuangpinLink"')
    utility = source / 'include/WeaselUtility.h'
    replace_pattern(utility, r'(?ms)^inline std::wstring get_weasel_ime_name\(\).*?^}',
                    'inline std::wstring get_weasel_ime_name() { return L"双拼互联"; }')
    replace(utility, r'Software\\Rime\\Weasel', r'Software\\ShuangpinLink\\IME')
    replace(utility, 'rime.weasel', 'rime.shuangpin_link')
    replace(utility, '// data directories\n', r'''inline bool CanLaunchUserProcess() {
  HANDLE token = nullptr;
  if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
    return false;
  TOKEN_ELEVATION elevation{};
  DWORD size = 0;
  const BOOL success = GetTokenInformation(token, TokenElevation, &elevation,
                                           sizeof(elevation), &size);
  CloseHandle(token);
  return success && !elevation.TokenIsElevated;
}

// data directories
''')
    ipc = source / 'include/WeaselIPC.h'
    replace(ipc, 'WeaselIPCWindow_1.0', 'ShuangpinLinkIPCWindow_1.0')
    replace(ipc, 'WeaselNamedPipe', 'ShuangpinLinkNamedPipe')
    replace(source / 'WeaselIPCServer/WeaselServerImpl.cpp',
            '(WEASEL)Furandōru-Sukāretto-', 'ShuangpinLinkEngine-')

    utility_cpp = source / 'RimeWithWeasel/WeaselUtility.cpp'
    replace_pattern(utility_cpp, r'(?ms)^fs::path WeaselUserDataPath\(\).*?^}', r'''
fs::path WeaselUserDataPath() {
  wchar_t path[32768]{};
  DWORD length = ExpandEnvironmentStringsW(L"%APPDATA%\\ShuangpinLink\\Rime", path, ARRAYSIZE(path));
  if (!length || length > ARRAYSIZE(path) || path[0] == L'%')
    throw std::runtime_error("Unable to obtain the user input data directory");
  return fs::path(path);
}'''.lstrip())
    handler = source / 'RimeWithWeasel/RimeWithWeasel.cpp'
    replace(handler, 'rime.weasel', 'rime.shuangpin_link', expected=8)
    replace(handler, '"weasel"', '"shuangpin_link"', expected=3)
    replace(handler, 'WeaselDeployerMutex', 'ShuangpinLinkDeployerMutex')
    shutil.copyfile(native / 'HabitVault.h', handler.parent / 'HabitVault.h')
    replace(handler, '#include "stdafx.h"', '#include "stdafx.h"\n#include "HabitVault.h"')
    replace(handler, '  RimeSessionId session_id = (RimeSessionId)rime_api->create_session();',
            '  RimeSessionId session_id = (RimeSessionId)rime_api->create_session();\n'
            '  habit_vault::attach(rime_api, session_id, WeaselUserDataPath() / L"link_habits");')
    replace(handler, '  rime_api->initialize(NULL);',
            '  std::error_code directoryError;\n'
            '  std::filesystem::create_directories(WeaselUserDataPath() / L"link_habits", directoryError);\n'
            '  rime_api->initialize(NULL);')

    # The focus message already carries one DWORD. Pass the field privacy state with
    # that message before processing the first key in each document or control.
    for path in (source / 'include/WeaselIPC.h', source / 'WeaselIPC/WeaselClientImpl.h'):
        replace(path, '  void FocusIn();', '  void FocusIn(DWORD privateField = 1);')
    client = source / 'WeaselIPC/WeaselClientImpl.cpp'
    replace(client, 'void Client::FocusIn() {\n  m_pImpl->FocusIn();',
            'void Client::FocusIn(DWORD privateField) {\n  m_pImpl->FocusIn(privateField);')
    replace(client, 'void ClientImpl::FocusIn() {\n  DWORD client_caps = 0; /* TODO */',
            'void ClientImpl::FocusIn(DWORD client_caps) {')
    focus_head = 'void RimeWithWeaselHandler::FocusIn(DWORD client_caps, WeaselSessionId ipc_id) {'
    replace_pattern(handler, '(?s)' + re.escape(focus_head) + r'.*?if \(m_disabled\)\s*return;',
                    lambda m: m[0] + '''
  const auto session = to_session_id(ipc_id);
  if (session) {
    rime_api->clear_composition(session);
    rime_api->set_option(session, "link_private", client_caps != 0);
    rime_api->set_option(session, "incognito_mode", client_caps != 0);
    if (client_caps == 0) habit_vault::attach_shortcuts(rime_api, session);
    rime_api->set_option(session, "link_new_editor", !rime_api->get_option(session, "link_new_editor"));
  }''')

    tsf = source / 'WeaselTSF'
    shutil.copyfile(native / 'EnglishCorrection.h', tsf / 'EnglishCorrection.h')
    corrections = (ROOT / 'rime/english_corrections.tsv').read_text(encoding='ascii').splitlines()
    entries = [tuple(row.split('\t')) for row in corrections]
    if len({typo for typo, _ in entries}) != len(entries) or any(
            not re.fullmatch(r'[a-z]{3,24}', word) for entry in entries for word in entry):
        raise ValueError('Invalid English correction table')
    (tsf / 'LinkEnglishWords.h').write_text(
        '#pragma once\n#include <string_view>\n#include <utility>\n'
        'constexpr std::pair<std::wstring_view, std::wstring_view> kLinkEnglishWords[] = {\n'
        + ''.join(f'  {{L"{typo}", L"{spelling}"}},\n' for typo, spelling in entries) + '};\n',
        encoding='ascii')
    key_events = tsf / 'KeyEventSink.cpp'
    replace(tsf / 'KeyEvent.cpp', '  // set keycode', '''  if (vkey >= '0' && vkey <= '9' &&
      (result.mask & ibus::SHIFT_MASK) && (result.mask & ibus::CONTROL_MASK) &&
      !(result.mask & ibus::ALT_MASK)) {
    result.keycode = vkey;
    return true;
  }

  // set keycode''')
    shutil.copyfile(native / 'InputContext.h', tsf / 'InputContext.h')
    replace(key_events, '#include "CandidateList.h"', '#include "CandidateList.h"\n#include "InputContext.h"')
    replace(tsf / 'WeaselTSF.h', '  weasel::Status _status;', '''  com_ptr<ITfContext> _linkFocusedContext;
  HWND _linkFocusedWindow = nullptr;
  bool _linkMasked = false;
  bool _linkPrivateEditor = false;
  weasel::Status _status;''')
    for path in (key_events, tsf / 'WeaselTSF.h'):
        replace(path, '_ProcessKeyEvent(WPARAM', '_ProcessKeyEvent(ITfContext* context, WPARAM')
    replace(key_events, '_ProcessKeyEvent(wParam, lParam, pfEaten);',
            '_ProcessKeyEvent(pContext, wParam, lParam, pfEaten);', expected=4)
    replace(key_events, '  weasel::KeyEvent ke;', '''  const HWND focus = GetFocus();
  const bool masked = link_english::PasswordControl(focus);
  if (!_linkFocusedContext || _linkFocusedContext.p != context || _linkFocusedWindow != focus || _linkMasked != masked) {
    const HRESULT permission = LinkEditorPermission(this, context, _tfClientId);
    _linkPrivateEditor = permission == S_FALSE;
    m_client.FocusIn(permission == S_OK ? 0 : 1);
    _linkFocusedContext = context;
    _linkFocusedWindow = focus;
    _linkMasked = masked;
  }
  if (masked || _linkPrivateEditor) {
    *pfEaten = FALSE;
    return;
  }
  weasel::KeyEvent ke;''')
    replace(key_events, '  if (fForeground)\n', '  _linkFocusedContext.Release();\n  if (fForeground)\n')
    replace(tsf / 'ThreadMgrEventSink.cpp', '  _InitTextEditSink(pDocMgrFocus);',
            '  if (pDocMgrFocus != pDocMgrPrevFocus) _linkFocusedContext.Release();\n'
            '  _InitTextEditSink(pDocMgrFocus);')
    edits = tsf / 'TextEditSink.cpp'
    replace(edits, '#include "WeaselTSF.h"', '#include "WeaselTSF.h"\n#include "EnglishCorrection.h"')
    replace(edits, '  /* did the selection change? */', '''  // Some hosts reuse a document context while changing a field's privacy scope.
  const GUID* scope = &link_english::InputScopeProperty;
  com_ptr<IEnumTfRanges> changedScopes;
  if (pContext == _linkFocusedContext.p &&
      pEditRecord->GetTextAndPropertyUpdates(0, &scope, 1, &changedScopes) == S_OK && changedScopes) {
    com_ptr<ITfRange> changed;
    ULONG count = 0;
    if (changedScopes->Next(1, &changed, &count) == S_OK && count)
      _linkFocusedContext.Release();
  }

  /* did the selection change? */''')
    replace(tsf / 'WeaselTSF.cpp', '  m_client.StartSession();',
            '  m_client.StartSession();\n  _linkFocusedContext.Release();')
    for test in (True, False):
        action = 'OnTestKeyDown' if test else 'OnKeyDown'
        # Some TSF hosts only call OnTestKeyDown. Follow the normal input path
        # and use its pending flag so OnKeyDown cannot apply the same space twice.
        pending = '\n      _fTestKeyDownPending = TRUE;' if test else ''
        replace_pattern(key_events, rf'(?m)^(STDAPI WeaselTSF::{action}\([^{{]+\{{)\n',
            lambda match: match[1] + f'''
  if (wParam == VK_SPACE && !_fTestKeyDownPending)
    link_english::Trace("key event, ascii mode", S_OK, _status.ascii_mode);
  if (wParam == VK_SPACE && pContext && _status.ascii_mode && !_fTestKeyDownPending &&
      !(_isToOpenClose && !_IsKeyboardOpen()) && !_IsKeyboardDisabled() &&
      link_english::EnabledForSpace(lParam)) {{
    if (!_status.composing && link_english::HandleSpace(this, pContext, _tfClientId)) {{
      _fTestKeyUpPending = FALSE;{pending}
      *pfEaten = TRUE;
      return S_OK;
    }}
    _linkEnglishContext = pContext;
  }}
''')
    replace(tsf / 'WeaselTSF.h', '  weasel::Status _status;', '  weasel::Status _status;\n  com_ptr<ITfContext> _linkEnglishContext;')
    session = tsf / 'EditSession.cpp'
    replace(session, '#include "ResponseParser.h"', '#include "ResponseParser.h"\n#include "EnglishCorrection.h"')
    replace(session, '  bool ok = m_client.GetResponseData(std::ref(parser));', '''  bool ok = m_client.GetResponseData(std::ref(parser));
  if (_linkEnglishContext) {
    if (ok && _linkEnglishContext.p == _pEditSessionContext.p)
      link_english::CorrectCompositionCommit(_pEditSessionContext, ec, commit);
    _linkEnglishContext.Release();
  }''')
    globals_cpp = tsf / 'Globals.cpp'
    add_passive_predictions(source, native)
    bypass_editor_shortcuts(source)
    service = tsf / 'WeaselTSF.cpp'
    replace(service, 'STDAPI WeaselTSF::Deactivate() {', """bool WeaselTSF::_LinkSystemInput() {
  if ((GetKeyState(VK_LWIN) | GetKeyState(VK_RWIN) |
       GetAsyncKeyState(VK_LWIN) | GetAsyncKeyState(VK_RWIN)) & 0x8000)
    return true;
  GUITHREADINFO info{};
  info.cbSize = sizeof(info);
  if (!GetGUIThreadInfo(GetCurrentThreadId(), &info)) return false;
  if (info.flags & (GUI_INMENUMODE | GUI_SYSTEMMENUMODE | GUI_POPUPMENUMODE))
    return true;
  HWND focus = info.hwndFocus ? info.hwndFocus : info.hwndActive;
  if (!focus) return false;
  wchar_t name[64]{};
  GetClassNameW(focus, name, ARRAYSIZE(name));
  return !wcscmp(name, L"Shell_TrayWnd") || !wcscmp(name, L"Shell_SecondaryTrayWnd") ||
         !wcscmp(name, L"MSTaskListWClass") ||
         !wcscmp(name, L"#32768");
}

STDAPI WeaselTSF::Deactivate() {""")
    # Opt out only on the shell taskbar UI thread. Explorer address bars,
    # rename fields and search windows on their own threads retain the IME.
    replace(service, '  _activateFlags = dwFlags;', """  _activateFlags = dwFlags;
  HWND tray = FindWindowW(L"Shell_TrayWnd", nullptr);
  if (tray && GetWindowThreadProcessId(tray, nullptr) == GetCurrentThreadId())
    return S_OK;""")
    replace(service, 'STDAPI WeaselTSF::Deactivate() {',
            'STDAPI WeaselTSF::Deactivate() {\n  if (!_pThreadMgr) return S_OK;')
    # Balance the thread focus subscription. The upstream teardown removed
    # the thread manager sink twice and kept the focus callback alive.
    replace(service, '  _UninitCompartment();\n\n  _UninitThreadMgrEventSink();', '  _UninitCompartment();')
    replace(service, '  m_client.EndSession();', '  _UninitThreadFocusSink();\n  m_client.EndSession();')
    replace(service, 'void WeaselTSF::_UninitThreadFocusSink() {', """void WeaselTSF::_UninitThreadFocusSink() {
  if (!_pThreadMgr || _dwThreadFocusSinkCookie == TF_INVALID_COOKIE) return;""")
    replace(service, '  if (FAILED(pSource->UnadviseSink(_dwThreadFocusSinkCookie)))\n    return;',
            '  const DWORD cookie = _dwThreadFocusSinkCookie;\n  _dwThreadFocusSinkCookie = TF_INVALID_COOKIE;\n  pSource->UnadviseSink(cookie);')
    replace(service, '  _EnsureServerConnected();', '  if (!_LinkSystemInput()) _EnsureServerConnected();')
    replace(service, 'STDMETHODIMP WeaselTSF::OnSetThreadFocus() {',
            'STDMETHODIMP WeaselTSF::OnSetThreadFocus() {\n  if (!_pThreadMgr || _LinkSystemInput()) return S_OK;')
    replace(service, 'STDMETHODIMP WeaselTSF::OnKillThreadFocus() {',
            'STDMETHODIMP WeaselTSF::OnKillThreadFocus() {\n  if (!_pThreadMgr || (!_IsComposing() && !_linkPredictionContext && !_status.composing)) return S_OK;')
    replace(tsf / 'KeyEventSink.cpp', '  if (fForeground)\n    m_client.FocusIn();', """  if (fForeground && _LinkSystemInput()) return S_OK;
  if (!fForeground && !_IsComposing() && !_linkPredictionContext && !_status.composing &&
      (_linkDismissBeforeTyping || _LinkSystemInput())) return S_OK;
  if (fForeground)
    m_client.FocusIn();""")
    streamline_input_ipc(source)
    for old, new in (
        ('c_clsidTextService', '0xa6d4a312, 0x7df3, 0x4bd0, {0x9d, 0x84, 0xbb, 0xd2, 0x5b, 0xc6, 0x0a, 0xa1}'),
        ('c_guidProfile', '0x40cfbb46, 0x1eb1, 0x41f3, {0xa3, 0x36, 0x75, 0xcb, 0x9a, 0x13, 0x7b, 0xd2}'),
        ('c_guidLangBarItemButton', '0xd09bbf5c, 0x000a, 0x4970, {0xbc, 0xc0, 0x9d, 0x7c, 0xde, 0x3e, 0xdb, 0x54}'),
        ('c_guidDisplayAttributeInput', '0x04440052, 0xa9ae, 0x4868, {0xb0, 0x7a, 0xde, 0x59, 0x2f, 0x37, 0xb0, 0x35}'),
        ('GUID_IME_MODE_PRESERVED_KEY', '0xbfb3abcf, 0xd608, 0x491e, {0x88, 0x27, 0x05, 0x62, 0x8e, 0x49, 0x23, 0xe5}'),
    ):
        replace_pattern(globals_cpp, rf'(?ms)(?:// \{{[0-9A-F-]+\}}\n)?(?:static )?const GUID {old} = \{{.*?\}};',
                        f'const GUID {old} = {{{new}}};')
    replace(tsf / 'dllmain.cpp', '      SetUnhandledExceptionFilter(_UnhandledExceptionFilter);\n', '')
    replace(tsf / 'dllmain.cpp', 'rime.weasel', 'rime.shuangpin_link')
    replace(tsf / 'DisplayAttributeInfo.cpp', 'Weasel Display Attribute Input', '双拼互联输入标记')
    replace(tsf / 'WeaselTSF.cpp', r'Software\\Rime\\weasel', r'Software\\ShuangpinLink\\IME')
    replace(tsf / 'WeaselTSF.cpp', '#include <thread>\n', '#include <atomic>\n#include <thread>\n')
    replace_pattern(tsf / 'WeaselTSF.cpp', r'(?ms)^static unsigned int retry = 0;.*?^}', r'''
bool WeaselTSF::_EnsureServerConnected() {
  if (m_client.SessionReady())
    return true;
  const ULONGLONG now = GetTickCount64();
  if (now < _linkNextConnect)
    return false;
  _linkNextConnect = now + 250;
  _Reconnect();
  if (m_client.SessionReady()) {
    _linkNextConnect = 0;
    return true;
  }
  if (!CanLaunchUserProcess())
    return false;
  static std::atomic<ULONGLONG> next_launch{0};
  auto allowed = next_launch.load();
  if (now < allowed || !next_launch.compare_exchange_strong(allowed, now + 1500))
    return false;
  const auto root = _GetRootDir();
  if (!root.empty()) {
    const auto server = std::filesystem::path(root) / L"ShuangpinImeServer.exe";
    ShellExecuteW(nullptr, L"open", server.c_str(), nullptr, root.c_str(), SW_HIDE);
  }
  return false;
}'''.lstrip())
    replace(tsf / 'WeaselTSF.h', '  bool _EnsureServerConnected();',
            '  ULONGLONG _linkNextConnect = 0;\n  bool _EnsureServerConnected();')
    bar = tsf / 'LanguageBar.cpp'
    replace_pattern(bar, r'(?ms)^static LPCWSTR GetWeaselRegName\(\).*?(?=^CLangBarItemButton::CLangBarItemButton)', '')
    replace(bar, 'WeaselTSF Button', '双拼互联', expected=2)
    replace_pattern(bar, r'(?ms)^std::wstring WeaselTSF::_GetRootDir\(\).*?^}', r'''
std::wstring WeaselTSF::_GetRootDir() {
  wchar_t path[32768]{};
  const DWORD length = GetModuleFileNameW(g_hInst, path, ARRAYSIZE(path));
  if (!length || length >= ARRAYSIZE(path))
    return {};
  return std::filesystem::path(path).parent_path().wstring();
}'''.lstrip())
    replace_pattern(bar, r'(?ms)^void WeaselTSF::_HandleLangBarMenuSelect\(UINT wID\).*?^}', r'''
void WeaselTSF::_HandleLangBarMenuSelect(UINT command) {
  if (command == ID_WEASELTRAY_ENABLE_ASCII || command == ID_WEASELTRAY_DISABLE_ASCII) {
    m_client.TrayCommand(command);
    return;
  }
  if (command != ID_WEASELTRAY_SETTINGS || !CanLaunchUserProcess())
    return;
  wchar_t path[32768]{};
  const DWORD length = ExpandEnvironmentStringsW(
      L"%LOCALAPPDATA%\\ShuangpinLink\\app\\ShuangpinLink.exe", path, ARRAYSIZE(path));
  if (length && length <= ARRAYSIZE(path) && path[0] != L'%')
    ShellExecuteW(nullptr, L"open", path, nullptr, nullptr, SW_SHOWNORMAL);
}'''.lstrip())
    # The 32-bit binary registers its COM server view; the 64-bit binary owns the shared TIP profile.
    replace(tsf / 'Server.cpp', '  if (!RegisterServer() || !RegisterProfiles() || !RegisterCategories()) {',
            '  if (!RegisterServer()\n#ifdef _WIN64\n      || !RegisterProfiles() || !RegisterCategories()\n#endif\n  ) {')
    replace(tsf / 'Server.cpp', '  UnregisterProfiles();\n  UnregisterCategories();',
            '#ifdef _WIN64\n  UnregisterProfiles();\n  UnregisterCategories();\n#endif')

    server = source / 'WeaselServer'
    server_header = server / 'WeaselServerApp.h'
    replace(server_header, '#include <winsparkle.h>\n', '')
    replace(server_header, '#include "WeaselTrayIcon.h"\n', '')
    replace(server_header, '  WeaselTrayIcon tray_icon;\n', '')
    replace(server_header, '  void SetupMenuHandlers();\n\n', '')
    replace_pattern(server_header, r'(?ms)^  static bool check_update\(\).*?^  }\n', '')
    server_main = server / 'WeaselServer.cpp'
    replace(server_main, '#include <winsparkle.h>\n', '')
    replace(server_main, '#include "WeaselService.h"\n', '#include "WeaselServerApp.h"\n')
    replace_pattern(server_main, r'(?ms)^  // restart if already running.*?^  }\n\n  bool check_updates.*?^  }\n', r'''
  weasel::Client client;
  if (client.Connect()) {
    if (quit)
      client.ShutdownServer();
    return 0;
  }
  if (quit)
    return 0;
'''.lstrip('\n'))
    server_project = server / 'WeaselServer.vcxproj'
    for entry in ('WeaselService', 'WeaselTrayIcon'):
        replace(server_project, f'    <ClCompile Include="{entry}.cpp" />\n', '')

    deployer = source / 'WeaselDeployer/WeaselDeployer.vcxproj'
    for entry in ('Configurator', 'DictManagementDialog', 'SwitcherSettingsDialog',
                  'UIStyleSettings', 'UIStyleSettingsDialog'):
        replace(deployer, f'    <ClCompile Include="{entry}.cpp" />\n', '')
    replace(deployer, '<PrecompiledHeader>Use</PrecompiledHeader>',
            '<PrecompiledHeader>Use</PrecompiledHeader>\n      <LanguageStandard>stdcpp17</LanguageStandard>',
            expected=4)

    for project, original_filename, branded in (
        (tsf, 'WeaselTSF', 'ShuangpinIme'),
        (server, 'WeaselServer', 'ShuangpinImeServer'),
        (source / 'WeaselDeployer', 'WeaselDeployer', 'ShuangpinImeDeployer'),
    ):
        resource = project / f'{original_filename}.rc'
        encoding = 'utf-16' if resource.read_bytes().startswith((b'\xff\xfe', b'\xfe\xff')) else 'utf-8-sig'
        content = resource.read_text(encoding=encoding)
        filename = branded + ('.dll' if project == tsf else '.exe')
        identities = {'InternalName': branded, 'OriginalFilename': filename}
        content = re.sub(r'(?m)^(\s*VALUE "(CompanyName|FileDescription|InternalName|OriginalFilename|ProductName)",[ \t]*)[^\n]+',
                         lambda match: f'{match[1]}"{identities.get(match[2], "双拼互联")}"', content)
        content = content.replace('VALUE "FileVersion", FILE_VERSION', f'VALUE "FileVersion", "{version}.0"')
        content = content.replace('小狼毫', '双拼互联').replace('afxres.h', 'winres.h')
        if project == server:
            content = re.sub(r'(?ms)^\w+ APPCAST\s*\nBEGIN\s*\n.*?^END\n', '', content)
        if project == tsf:
            content = re.sub(r'(?ms)^(IDR_MENU_POPUP\w* MENU)\nBEGIN.*?^END',
                             r'\1\nBEGIN\n    POPUP "双拼互联"\n    BEGIN\n        MENUITEM "双拼互联设置", ID_WEASELTRAY_SETTINGS\n    END\nEND', content)
        resource.write_text(content, encoding=encoding)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--checkout', required=True, type=Path)
    parser.add_argument('--source', required=True, type=Path)
    parser.add_argument('--boost', required=True, type=Path)
    parser.add_argument('--version', required=True)
    args = parser.parse_args()
    git = ['git', '-c', f'safe.directory={args.checkout.resolve().as_posix()}', '-C', str(args.checkout)]
    actual = subprocess.check_output(git + ['rev-parse', 'HEAD'], text=True).strip()
    if actual != WEASEL_REVISION:
        raise RuntimeError(f'Unexpected native upstream revision {actual}')
    archive = subprocess.check_output(git + ['archive', '--format=zip', 'HEAD'])
    with ZipFile(BytesIO(archive)) as zipfile:
        zipfile.extractall(args.source)
    write_overlay(args.source, args.version, args.boost)


if __name__ == '__main__':
    main()
