#pragma once

static bool LinkCanEditPredictions(RimeSessionId session) {
  return session && rime_api->get_option(session, "link_vault_ready") &&
         rime_api->get_option(session, "prediction") &&
         !rime_api->get_option(session, "link_private") &&
         !rime_api->get_option(session, "ascii_mode");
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
    default: return false;
  }
  // The last page may be short. Only the engine knows its full page size.
  RIME_STRUCT(RimeContext, ctx);
  if (!rime_api->get_context(session, &ctx)) return false;
  const int slot = LOBYTE(request);
  const auto& page = ctx.menu;
  const auto index = static_cast<long long>(page.page_no) * page.page_size + slot;
  const bool valid = ctx.composition.length == 0 && page.page_no >= 0 && page.page_size > 0 &&
                     slot < page.num_candidates && slot < page.page_size && index <= 255;
  rime_api->free_context(&ctx);
  if (!valid) return false;

  const auto option = std::string("link_predict_") + action + "_" + std::to_string(index);
  rime_api->set_option(session, option.c_str(), !rime_api->get_option(session, option.c_str()));
  _Respond(ipc_id, eat);
  _UpdateUI(ipc_id);
  return true;
}
