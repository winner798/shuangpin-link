#pragma once
#include <cstring>

static bool LinkCanEditPredictions(RimeSessionId session) {
  return session && rime_api->get_option(session, "link_vault_ready") &&
         !rime_api->get_option(session, "link_private") &&
         !rime_api->get_option(session, "incognito_mode") &&
         !rime_api->get_option(session, "ascii_mode");
}

static bool LinkCanEditSpelling(RimeSessionId session) {
  const char* spelling = rime_api->get_input(session);
  if (!spelling || !*spelling) return false;
  const auto size = std::strlen(spelling);
  return size <= 64 && std::strspn(spelling, "abcdefghijklmnopqrstuvwxyz;'") == size;
}

bool RimeWithWeaselHandler::EditPrediction(DWORD request, WeaselSessionId ipc_id, EatLine eat) {
  if (m_disabled || !ipc_id || ipc_id != m_active_session || !HIWORD(request)) return false;
  const auto& state = get_session_status(ipc_id);
  const auto session = state.session_id;
  if (state.predictionRevision != HIWORD(request) || !LinkCanEditPredictions(session))
    return false;

  const char* action;
  switch (HIBYTE(request)) {
    case LinkPinPrediction: action = "pin"; break;
    case LinkPromotePrediction: action = "up"; break;
    case LinkDemotePrediction: action = "down"; break;
    case LinkDeletePrediction: action = "delete"; break;
    case LinkUndoPrediction: action = "undo"; break;
    default: return false;
  }
  // The last page may be short. Only the engine knows its full page size.
  RIME_STRUCT(RimeContext, ctx);
  if (!rime_api->get_context(session, &ctx)) return false;
  const int slot = LOBYTE(request);
  const auto& page = ctx.menu;
  const bool typed = ctx.composition.length != 0;
  const auto index = static_cast<long long>(page.page_no) * page.page_size + slot;
  const bool valid = (typed ? LinkCanEditSpelling(session) : rime_api->get_option(session, "prediction")) &&
                     (typed || HIBYTE(request) != LinkUndoPrediction) &&
                     page.page_no >= 0 && page.page_size > 0 &&
                     slot < page.num_candidates && slot < page.page_size && index <= 255 &&
                     (!typed || !page.candidates[slot].comment ||
                      std::strcmp(page.candidates[slot].comment, reinterpret_cast<const char*>(u8"短语")) != 0);
  rime_api->free_context(&ctx);
  if (!valid) return false;

  const auto option = std::string(typed ? "link_typed_" : "link_predict_") + action + "_" + std::to_string(index);
  rime_api->set_option(session, option.c_str(), !rime_api->get_option(session, option.c_str()));
  _Respond(ipc_id, eat);
  _UpdateUI(ipc_id);
  return true;
}
