#include <UIAutomation.h>
#include <windows.h>
#include <wrl/client.h>

#include <cstdio>
#include <cstdlib>
#include <iterator>
#include <string>

using Microsoft::WRL::ComPtr;

namespace
{
    struct ComApartment
    {
        HRESULT result = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
        ~ComApartment()
        {
            if (SUCCEEDED(result)) CoUninitialize();
        }
    };

    int Fail(const wchar_t* step, HRESULT result)
    {
        std::fwprintf(stderr, L"%lsに失敗しました。HRESULT=0x%08lX\n", step, static_cast<unsigned long>(result));
        return 1;
    }

    HRESULT FindById(IUIAutomation2* automation, IUIAutomationElement* root,
        const wchar_t* automationId, ComPtr<IUIAutomationElement>& result)
    {
        VARIANT value;
        VariantInit(&value);
        value.vt = VT_BSTR;
        value.bstrVal = SysAllocString(automationId);
        if (value.bstrVal == nullptr) return E_OUTOFMEMORY;

        ComPtr<IUIAutomationCondition> condition;
        HRESULT hr = automation->CreatePropertyCondition(UIA_AutomationIdPropertyId, value,
            condition.GetAddressOf());
        VariantClear(&value);
        if (FAILED(hr)) return hr;
        if (!condition) return E_POINTER;

        hr = root->FindFirst(TreeScope_Descendants, condition.Get(), result.GetAddressOf());
        if (FAILED(hr)) return hr;
        return result ? S_OK : UIA_E_ELEMENTNOTAVAILABLE;
    }

    HRESULT SetValue(IUIAutomation2* automation, IUIAutomationElement* root, const std::wstring& role)
    {
        ComPtr<IUIAutomationElement> field;
        HRESULT hr = FindById(automation, root, L"入力欄", field);
        if (FAILED(hr)) return hr;

        ComPtr<IUIAutomationValuePattern> pattern;
        hr = field->GetCurrentPatternAs(UIA_ValuePatternId, __uuidof(IUIAutomationValuePattern),
            reinterpret_cast<void**>(pattern.GetAddressOf()));
        if (FAILED(hr)) return hr;
        if (!pattern) return E_POINTER;

        const std::wstring value = L"POC-" + role + L"-VALUE";
        BSTR text = SysAllocString(value.c_str());
        if (text == nullptr) return E_OUTOFMEMORY;
        hr = pattern->SetValue(text);
        SysFreeString(text);
        return hr;
    }

    HRESULT Invoke(IUIAutomation2* automation, IUIAutomationElement* root)
    {
        ComPtr<IUIAutomationElement> button;
        HRESULT hr = FindById(automation, root, L"加算ボタン", button);
        if (FAILED(hr)) return hr;

        ComPtr<IUIAutomationInvokePattern> pattern;
        hr = button->GetCurrentPatternAs(UIA_InvokePatternId, __uuidof(IUIAutomationInvokePattern),
            reinterpret_cast<void**>(pattern.GetAddressOf()));
        if (FAILED(hr)) return hr;
        if (!pattern) return E_POINTER;
        return pattern->Invoke();
    }
}

int wmain(int argc, wchar_t** argv)
{
    if (argc != 5) return Fail(L"引数", E_INVALIDARG);
    const std::wstring action = argv[1];
    const std::wstring focusSetting = argv[2];
    const auto rawHandle = std::wcstoull(argv[3], nullptr, 16);
    const std::wstring role = argv[4];
    if (rawHandle == 0 || (action != L"set" && action != L"invoke" && action != L"both") ||
        (focusSetting != L"true" && focusSetting != L"false") ||
        (role != L"Codex" && role != L"Claude"))
        return Fail(L"引数", E_INVALIDARG);

    const HWND target = reinterpret_cast<HWND>(rawHandle);
    wchar_t title[256]{};
    const int titleLength = GetWindowTextW(target, title, static_cast<int>(std::size(title)));
    const std::wstring expectedTitle = L"DimensionDesk 技術実証・" + role;
    if (!IsWindow(target) || titleLength == 0 || expectedTitle != title)
    {
        std::fwprintf(stderr, L"対象窓が試験専用窓と一致しません。\n");
        return 1;
    }

    ComApartment apartment;
    if (FAILED(apartment.result)) return Fail(L"CoInitializeEx", apartment.result);

    ComPtr<IUIAutomation2> automation;
    HRESULT hr = CoCreateInstance(CLSID_CUIAutomation8, nullptr, CLSCTX_INPROC_SERVER,
        __uuidof(IUIAutomation2), reinterpret_cast<void**>(automation.GetAddressOf()));
    if (FAILED(hr)) return Fail(L"UI Automationクライアント生成", hr);
    if (!automation) return Fail(L"UI Automationクライアント生成", E_POINTER);

    const BOOL requestedAutoSetFocus = focusSetting == L"true" ? TRUE : FALSE;
    hr = automation->put_AutoSetFocus(requestedAutoSetFocus);
    if (FAILED(hr)) return Fail(L"AutoSetFocus設定", hr);
    BOOL autoSetFocus = !requestedAutoSetFocus;
    hr = automation->get_AutoSetFocus(&autoSetFocus);
    if (FAILED(hr)) return Fail(L"AutoSetFocus読戻し", hr);
    if (autoSetFocus != requestedAutoSetFocus) return Fail(L"AutoSetFocus設定の読戻し", E_FAIL);

    ComPtr<IUIAutomationElement> root;
    hr = automation->ElementFromHandle(target, root.GetAddressOf());
    if (FAILED(hr)) return Fail(L"試験窓のUIA要素取得", hr);
    if (!root) return Fail(L"試験窓のUIA要素取得", E_POINTER);
    BSTR currentName = nullptr;
    hr = root->get_CurrentName(&currentName);
    if (FAILED(hr)) return Fail(L"試験窓のUIAタイトル取得", hr);
    const bool titleMatches = currentName != nullptr && expectedTitle == currentName;
    SysFreeString(currentName);
    if (!titleMatches)
    {
        std::fwprintf(stderr, L"UIAの対象窓が試験専用窓と一致しません。\n");
        return 1;
    }

    if (action == L"set" || action == L"both")
    {
        hr = SetValue(automation.Get(), root.Get(), role);
        if (FAILED(hr)) return Fail(L"入力値設定", hr);
    }
    if (action == L"invoke" || action == L"both")
    {
        hr = Invoke(automation.Get(), root.Get());
        if (FAILED(hr)) return Fail(L"ボタン操作", hr);
    }

    return 0;
}
