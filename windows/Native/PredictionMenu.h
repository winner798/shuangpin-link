#pragma once
#include <commctrl.h>

bool WeaselTSF::_CanEditPrediction(WORD revision) {
  const HWND editor = GetFocus();
  const bool typed = !_linkPredictionContext && _IsComposing();
  const HWND panel = typed ? _linkEditPanel : _linkPredictionPanel;
  return revision && revision == _linkPredictionRevision && _pEditSessionContext &&
         _linkFocusedContext.p == _pEditSessionContext.p && !_linkMasked && !_linkPrivateEditor &&
         (typed || _linkPredictionContext.p == _pEditSessionContext.p) &&
         _status.composing && !_linkDismissBeforeTyping && !_linkMenuOpen &&
         editor && editor == _linkFocusedWindow && GetAncestor(editor, GA_ROOT) == GetForegroundWindow() &&
         panel && IsWindowVisible(panel) && !_LinkSystemInput();
}

void WeaselTSF::_OpenPredictionMenu(size_t index, POINT position) {
  const WORD revision = _linkPredictionRevision;
  CComBSTR expected;
  if (!_CanEditPrediction(revision) || index > 255 ||
      FAILED(_cand->GetString(static_cast<UINT>(index), &expected)) || !expected.m_str)
    return;
  const bool typed = !_linkPredictionContext;
  const HWND panel = typed ? _linkEditPanel : _linkPredictionPanel;
  com_ptr<ITfContext> original = _pEditSessionContext;
  HMENU menu = CreatePopupMenu();
  if (!menu) return;
  const auto& page = _cand->CurrentPage();
  if (typed && index < page.comments.size() && page.comments[index].str == L"短语") {
    DestroyMenu(menu);
    return;
  }
  const bool first = page.currentPage == 0 && index == 0;
  const bool last = page.is_last_page && index + 1 == page.candies.size();
  AppendMenuW(menu, MF_STRING | MF_GRAYED, 0, expected.m_str);
  AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
  AppendMenuW(menu, MF_STRING, LinkPinPrediction, L"置顶");
  AppendMenuW(menu, first ? MF_GRAYED : MF_STRING, LinkPromotePrediction, L"上移一位");
  AppendMenuW(menu, last ? MF_GRAYED : MF_STRING, LinkDemotePrediction, L"下移一位");
  AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
  AppendMenuW(menu, MF_STRING, LinkDeletePrediction, typed ? L"屏蔽此候选" : L"删除此联想");
  if (typed) AppendMenuW(menu, MF_STRING, LinkUndoPrediction, L"撤销最近调整");

  // Keep the editor focused. The menu owns no WM_COMMAND IDs in the host.
  _linkMenuOpen = true;
  const UINT action = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON,
                                       position.x, position.y, panel, nullptr);
  _linkMenuOpen = false;
  DestroyMenu(menu);
  // TrackPopupMenuEx pumps messages. The editor, the menu page or even the
  // entire service can have been deactivated while the popup was visible.
  if (_pEditSessionContext.p != original.p || !_CanEditPrediction(revision)) return;
  GetCursorPos(&_linkPredictionCursor);
  _linkPointerDeadline = 0;
  if (!action) return;
  const DWORD request = MAKELONG(MAKEWORD(index, action), revision);
  com_ptr<ITfEditSession> edit;
  edit.Attach(new LinkCandidatePick(this, original, index, expected, request));
  HRESULT result;
  original->RequestEditSession(_tfClientId, edit, TF_ES_ASYNC | TF_ES_READWRITE, &result);
}

LRESULT CALLBACK WeaselTSF::_LinkPanelMessage(HWND window, UINT message, WPARAM wParam,
                                              LPARAM lParam, UINT_PTR, DWORD_PTR owner) {
  if (message == WM_RBUTTONDOWN || message == WM_RBUTTONUP) {
    com_ptr<WeaselTSF> service(reinterpret_cast<WeaselTSF*>(owner));
    POINT point{static_cast<short>(LOWORD(lParam)), static_cast<short>(HIWORD(lParam))};
    const int index = service->_cand->CandidateAt(point);
    if (message == WM_RBUTTONDOWN) {
      service->_linkRightPressed = index;
    } else {
      const int pressed = service->_linkRightPressed;
      service->_linkRightPressed = -1;
      if (index >= 0 && pressed == index && ClientToScreen(window, &point))
        service->_OpenPredictionMenu(static_cast<size_t>(index), point);
    }
    return 0;
  }
  return DefSubclassProc(window, message, wParam, lParam);
}
