#pragma once
#include <bcrypt.h>
#include <dpapi.h>
#include <filesystem>
#include <string>
#pragma comment(lib, "bcrypt.lib")
#pragma comment(lib, "crypt32.lib")
#pragma comment(lib, "advapi32.lib")

namespace habit_vault {
template<class Api, class Session>
void attach_shortcuts(Api* api, Session session) {
  DWORD size = 0;
  const auto path = L"Software\\ShuangpinLink\\IME";
  const auto name = L"CustomPhrasesV1";
  char purposeText[] = "ShuangpinLink.Shortcuts.v1";
  DATA_BLOB purpose{sizeof(purposeText) - 1, reinterpret_cast<BYTE*>(purposeText)};
  if (RegGetValueW(HKEY_CURRENT_USER, path, name, RRF_RT_REG_BINARY, nullptr, nullptr, &size) != ERROR_SUCCESS ||
      !size || size > 32768) {
    api->set_property(session, "link_shortcuts", "\n");
    return;
  }
  std::string encrypted(size, '\0');
  if (RegGetValueW(HKEY_CURRENT_USER, path, name, RRF_RT_REG_BINARY, nullptr, encrypted.data(), &size) != ERROR_SUCCESS)
    return;
  DATA_BLOB input{size, reinterpret_cast<BYTE*>(encrypted.data())}, result{};
  if (!CryptUnprotectData(&input, nullptr, &purpose, nullptr, nullptr, CRYPTPROTECT_UI_FORBIDDEN, &result))
    return;
  if (result.cbData <= 24576) {
    std::string payload(reinterpret_cast<char*>(result.pbData), result.cbData);
    api->set_property(session, "link_shortcuts", payload.c_str());
    api->set_property(session, "link_shortcuts", "");
    SecureZeroMemory(payload.data(), payload.size());
  }
  SecureZeroMemory(result.pbData, result.cbData);
  LocalFree(result.pbData);
}

struct Secret {
  BYTE bytes[32]{};
  ~Secret() { SecureZeroMemory(bytes, sizeof(bytes)); }
};

inline bool load(Secret& key, const std::filesystem::path& directory) {
  const auto path = L"Software\\ShuangpinLink\\Secrets";
  const auto name = L"HabitsV1";
  BYTE wrapped[4096]{};
  DWORD size = sizeof(wrapped);
  auto status = RegGetValueW(HKEY_CURRENT_USER, path, name, RRF_RT_REG_BINARY,
                             nullptr, wrapped, &size);
  DATA_BLOB result{};
  if (status == ERROR_FILE_NOT_FOUND || status == ERROR_PATH_NOT_FOUND) {
    std::error_code error;
    if (std::filesystem::exists(directory / L"sealed-v1.userdb", error) || error)
      return false;
    if (BCryptGenRandom(nullptr, key.bytes, sizeof(key.bytes),
                        BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0) return false;
    DATA_BLOB raw{sizeof(key.bytes), key.bytes};
    if (!CryptProtectData(&raw, L"ShuangpinLink.Habits.v1", nullptr, nullptr,
                          nullptr, CRYPTPROTECT_UI_FORBIDDEN, &result)) return false;
    status = RegSetKeyValueW(HKEY_CURRENT_USER, path, name, REG_BINARY,
                             result.pbData, result.cbData);
    LocalFree(result.pbData);
    return status == ERROR_SUCCESS;
  }
  if (status != ERROR_SUCCESS || !size) return false;
  DATA_BLOB input{size, wrapped};
  if (!CryptUnprotectData(&input, nullptr, nullptr, nullptr, nullptr,
                          CRYPTPROTECT_UI_FORBIDDEN, &result)) return false;
  bool valid = result.cbData == sizeof(key.bytes);
  if (valid) memcpy(key.bytes, result.pbData, sizeof(key.bytes));
  SecureZeroMemory(result.pbData, result.cbData);
  LocalFree(result.pbData);
  return valid;
}

template<class Api, class Session>
void attach(Api* api, Session session, const std::filesystem::path& directory) {
  if (!session) return;
  Secret secret;
  if (!load(secret, directory)) return;
  constexpr char digits[] = "0123456789abcdef";
  char encoded[65]{};
  size_t i = 0;
  for (BYTE b : secret.bytes) {
    encoded[i++] = digits[b >> 4];
    encoded[i++] = digits[b & 15];
  }
  api->set_property(session, "link_vault_key", encoded);
  api->set_property(session, "link_vault_key", "");
  SecureZeroMemory(encoded, sizeof(encoded));
  if (api->get_option(session, "link_vault_ready")) {
    std::error_code error;
    std::filesystem::remove_all(directory / L"choices.userdb", error);
  }
}
}  // namespace habit_vault
