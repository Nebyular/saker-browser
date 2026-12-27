// Narrow x64 ABI adapter for WebKit 325461@main only. Public C declarations
// checked against that revision; no C++ WebKit ABI and no Apple frameworks.
// Native script worlds are renderer-owned, one per enabled extension. No
// privileged JavaScript is installed in the webpage's normal world.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <winhttp.h>
#include <bcrypt.h>
#include <string>
#include <vector>
#include <unordered_map>
#include <unordered_set>
#include <stdexcept>
#include <algorithm>
#include <memory>
#include <cstdint>
#include <cctype>
#include <limits>

using Ref=const void*;
using Mutable=void*;
using JSCallback=Ref(*)(Ref,Mutable,Mutable,size_t,const Ref[],Ref*);
struct ClientBase {int version;const void* info;};
struct BundleClient {ClientBase base;void(*created)(Ref,Ref,const void*);void(*destroyed)(Ref,Ref,const void*);void* group;void* received;void* receivedToPage;};
struct LoaderClient {ClientBase base;void* callbacks[18];};
struct WindowLoaderV1 {ClientBase base;void* callbacks[26];};
// Pinned V1 slots23/24/25 carry the exact native DOMWindowExtension identity
// across actual BFCache suspension/restoration and final cache/global eviction.
static_assert(sizeof(WindowLoaderV1)==224 && offsetof(WindowLoaderV1,callbacks[23])==200 && offsetof(WindowLoaderV1,callbacks[25])==216,"Pinned x64 V1 window lifecycle ABI");
// Pinned V9 appends willInjectUserScriptForFrame at pointer slot36. Unlike
// didClearWindowObject this callback runs before every actual user-script eval.
struct CreationLoaderV9 {ClientBase base;void* callbacks[37];};
static_assert(sizeof(CreationLoaderV9)==312 && offsetof(CreationLoaderV9,callbacks[36])==304,"Pinned x64 V9 loader ABI");
using PrepareCreationCallback=bool(*)(Mutable,uint64_t,uint64_t,uint64_t,uint64_t,uint64_t,Ref,Ref,const void*);
struct MenuClient {ClientBase base;void(*proposed)(Ref,Ref,Ref,Ref*,Ref*,const void*);};
static_assert(sizeof(BundleClient)==56 && sizeof(LoaderClient)==160,"Pinned x64 V1 bundle / V0 loader ABI");
static_assert(sizeof(MenuClient)==24,"Pinned x64 V0 bundle context-menu ABI");
#define API(name,ret,args) static ret(*name)args
API(WKBundleSetClient,void,(Ref,ClientBase*));
API(WKBundleSetExtensionPagePreparationCallbackV1,void,(Ref,PrepareCreationCallback,const void*));
API(WKExtensionPagePreparationSetLoaderClientV1,bool,(Mutable,const CreationLoaderV9*));
API(WKExtensionPagePreparationAddUserScriptV1,bool,(Mutable,Ref,Ref,unsigned,unsigned));
API(WKBundlePageCopyExtensionCreationBindingV1,Ref,(Ref));
API(WKBundlePageRetireExtensionCreationBindingV1,void,(Ref));
API(WKBundleFrameCopyExtensionDocumentProvenanceV1,Ref,(Ref));
API(WKBundleFrameCopyExtensionCurrentDocumentIdentityV2,Ref,(Ref));
API(WKBundlePageSetPageLoaderClient,void,(Ref,ClientBase*));
API(WKBundleDOMWindowExtensionCreate,Ref,(Ref,Ref));
API(WKBundleDOMWindowExtensionGetFrame,Ref,(Ref));
API(WKBundleDOMWindowExtensionGetScriptWorld,Ref,(Ref));
API(WKBundleFrameIsMainFrame,bool,(Ref));
API(WKBundleFrameGetPage,Ref,(Ref));
API(WKBundleFrameCopyURL,Ref,(Ref));
API(WKBundleFrameGetFrameLoadState,unsigned,(Ref));
// App-specific optional engine V1. Stock upstream binaries do not have these;
// unavailable exports fail CSS closed without an author-style DOM fallback.
API(WKBundleFrameCopyExtensionStyleDocumentIdentifierV1,Ref,(Ref));
API(WKBundleFrameAddExtensionStyleSheetV1,bool,(Ref,Ref,Ref,Mutable,Ref,uint32_t,Ref));
API(WKBundleFrameRemoveExtensionStyleSheetV1,bool,(Ref,Ref,Ref,Mutable,Ref,uint32_t));
API(WKBundleFrameCopyChildFrames,Ref,(Ref));
API(WKBundleFrameGetParentFrame,Ref,(Ref));
API(WKBundleFrameCopySecurityOrigin,Ref,(Ref));
API(WKSecurityOriginCopyToString,Ref,(Ref));
API(WKBundlePageGetMainFrame,Ref,(Ref));
API(WKArrayGetSize,size_t,(Ref));
API(WKArrayGetItemAtIndex,Ref,(Ref,size_t));
API(WKBundlePageSetContextMenuClient,void,(Ref,ClientBase*));
API(WKBundleHitTestResultCopyNodeHandle,Ref,(Ref));
API(WKBundleFrameGetJavaScriptWrapperForNodeForWorld,Ref,(Ref,Ref,Ref));
API(WKBundleNodeHandleCopyDocument,Ref,(Ref));
API(WKBundleNodeHandleCopyOwningDocumentFrame,Ref,(Ref));
API(WKBundleHitTestResultCopyAbsoluteLinkURL,Ref,(Ref));
API(WKBundleHitTestResultCopyAbsoluteImageURL,Ref,(Ref));
API(WKBundleHitTestResultCopyAbsoluteMediaURL,Ref,(Ref));
API(WKBundleHitTestResultCopyLinkLabel,Ref,(Ref));
API(WKBundleHitTestResultGetMediaType,uint32_t,(Ref));
API(WKBundleHitTestResultGetIsSelected,bool,(Ref));
API(WKDictionaryCreate,Ref,(const Ref*,const Ref*,size_t));
API(WKURLCopyString,Ref,(Ref));
API(WKBundleFrameForJavaScriptContext,Ref,(Ref));
API(WKBundleFrameGetJavaScriptContextForWorld,Mutable,(Ref,Ref));
API(WKBundleScriptWorldCreateWorld,Ref,());
API(WKBundleScriptWorldExposeClosedShadowRootsForExtensions,void,(Ref));
API(WKBundleScriptWorldNormalWorld,Ref,());
API(WKBundlePageAddUserScriptInWorld,void,(Ref,Ref,Ref,unsigned,unsigned));
API(WKBundlePageRemoveAllUserContent,void,(Ref));
API(WKBundlePostSynchronousMessage,void,(Ref,Ref,Ref,Ref*));
API(WKBundlePagePostMessage,void,(Ref,Ref,Ref));
API(WKBundlePagePostExtensionSynchronousMessageV2,bool,(Ref,Ref,Ref,Ref*));
API(WKBundleFramePostContentExtensionSynchronousMessageV1,bool,(Ref,Ref,Ref,Ref*));
API(WKBundlePostMessage,void,(Ref,Ref,Ref));
API(WKBundleIsProcessingUserGesture,bool,(Ref));
API(WKStringCreateWithUTF8CString,Ref,(const char*));
API(WKStringGetMaximumUTF8CStringSize,size_t,(Ref));
API(WKStringGetUTF8CString,size_t,(Ref,char*,size_t));
API(WKStringGetTypeID,unsigned,());
API(WKDataGetTypeID,unsigned,());
API(WKDataGetSize,size_t,(Ref));
API(WKDataGetBytes,const unsigned char*,(Ref));
API(WKGetTypeID,unsigned,(Ref));
API(WKRelease,void,(Ref));
API(WKRetain,Ref,(Ref));
API(JSGlobalContextCreate,Mutable,(Ref));
API(JSGlobalContextRelease,void,(Mutable));
API(JSGlobalContextRetain,Mutable,(Mutable));
API(JSContextGetGlobalObject,Mutable,(Ref));
API(JSStringCreateWithUTF8CString,Ref,(const char*));
API(JSStringCreateWithCharacters,Ref,(const uint16_t*,size_t));
API(JSStringRelease,void,(Ref));
API(JSStringGetMaximumUTF8CStringSize,size_t,(Ref));
API(JSStringGetUTF8CString,size_t,(Ref,char*,size_t));
API(JSValueMakeFromJSONString,Ref,(Ref,Ref));
API(JSValueCreateJSONString,Ref,(Ref,Ref,unsigned,Ref*));
API(JSValueToObject,Mutable,(Ref,Ref,Ref*));
API(JSValueToStringCopy,Ref,(Ref,Ref,Ref*));
API(JSValueToNumber,double,(Ref,Ref,Ref*));
API(JSValueMakeString,Ref,(Ref,Ref));
API(JSValueMakeBoolean,Ref,(Ref,bool));
API(JSValueProtect,void,(Ref,Ref));
API(JSValueUnprotect,void,(Ref,Ref));
API(JSLock,void,(Ref));
API(JSUnlock,void,(Ref));
API(JSValueToBoolean,bool,(Ref,Ref));
API(JSValueGetType,unsigned,(Ref,Ref));
API(JSObjectGetProperty,Ref,(Ref,Mutable,Ref,Ref*));
API(JSObjectGetPropertyAtIndex,Ref,(Ref,Mutable,unsigned,Ref*));
API(JSObjectSetProperty,void,(Ref,Mutable,Ref,Ref,unsigned,Ref*));
API(JSObjectMakeFunctionWithCallback,Mutable,(Ref,Ref,JSCallback));
API(JSContextGetGroup,Ref,(Ref));
API(JSContextGroupCreate,Ref,());
API(JSContextGroupRelease,void,(Ref));
API(JSGlobalContextCreateInGroup,Mutable,(Ref,Ref));
API(JSObjectMakeArray,Mutable,(Ref,size_t,const Ref[],Ref*));
API(JSObjectMakeError,Mutable,(Ref,size_t,const Ref[],Ref*));
API(JSObjectCopyPropertyNames,Ref,(Ref,Mutable));
API(JSPropertyNameArrayGetCount,size_t,(Ref));
API(JSPropertyNameArrayGetNameAtIndex,Ref,(Ref,size_t));
API(JSPropertyNameArrayRelease,void,(Ref));
API(JSObjectCallAsFunction,Ref,(Ref,Mutable,Mutable,size_t,const Ref[],Ref*));
API(JSEvaluateScript,Ref,(Ref,Ref,Mutable,Ref,int,Ref*));

static Ref bundle;
static bool requestContextMessage(const std::string&,Ref);
static bool requestPageMessage(Ref,const std::string&,Ref);
static void initializeRequestAPI();
static void resetRequestInterests();
static void setRequestInterests(bool);
static void requestPageDestroyed(Ref);
struct Script {std::vector<std::string> matches,js,css,excludeMatches,includeGlobs,excludeGlobs;std::string runAt;bool allFrames;std::string key,registrationId;bool matchAboutBlank=false;std::string world="ISOLATED";bool operator==(const Script&)const=default;};
struct Extension {std::string id;Ref world;std::vector<Script> scripts;std::string localeJson;std::vector<std::string> hostMatches;bool dynamicScripts=false,registeredScripts=false,styleSheets=false;std::string mainRevision;bool contextMenus=false,activeTab=false;std::vector<std::string> optionalHostMatches;};
// Logical IDs are trusted UI-process metadata for persistent owned windows.
// They do not make privileged pages ordinary content/injection targets.
struct Registration {std::string id,role,urlPrefix,epoch;int tabId=-1,windowId=-1;};
struct UserTab {int tabId,windowId;int nextFrame=0;std::unordered_map<Ref,int> childFrames;};
struct Document {
    std::string id,pageId,frameId,documentId,role,epoch;Ref page=nullptr,frame=nullptr,world=nullptr;Mutable context=nullptr,request=nullptr,match=nullptr,run=nullptr,result=nullptr,registeredRun=nullptr,views=nullptr,deliver=nullptr;
    int tabId=-1,windowId=-1,browserFrameId=0;bool mainFrame=false;
    std::string grantId,navigationId,nativeIdentity,nativeMetadata;
    std::string registrationId;
    bool registrationAboutBlank=false;
    // This is a native window observer, not a historical identity lookup. Only
    // its BFCache callback may seal a record for restoration. General extension
    // revocation still destroys both active and sealed records.
    Ref windowExtension=nullptr;bool cachedWindow=false;
    std::unordered_set<std::string> executedScripts;
    // The native map is keyed by function address. Root each function while it
    // is a key, so a collected address is never reused by another document.
    std::vector<Ref> rooted;
    ~Document(){for(auto value:rooted)JSValueUnprotect(context,value);if(windowExtension)WKRelease(windowExtension);if(context)JSGlobalContextRelease(context);if(frame)WKRelease(frame);}
};
static std::vector<Extension> extensions;
static std::unordered_map<Mutable,Document*> functions;
static std::vector<std::unique_ptr<Document>> documents;
// Script can remove documents. Keep the ID across any call that may run script
// and look the record up again; never keep the pointer or a vector iterator.
static Document* findDocument(const std::string& documentId){for(auto& doc:documents)if(doc->documentId==documentId)return doc.get();return nullptr;}
struct FrameLease {Ref value;explicit FrameLease(Ref frame):value(frame?WKRetain(frame):nullptr){}~FrameLease(){if(value)WKRelease(value);}FrameLease(const FrameLease&)=delete;FrameLease& operator=(const FrameLease&)=delete;};
struct ContextLease {Mutable value;explicit ContextLease(Ref context):value(JSGlobalContextRetain(const_cast<Mutable>(context))){}~ContextLease(){JSGlobalContextRelease(value);}ContextLease(const ContextLease&)=delete;ContextLease& operator=(const ContextLease&)=delete;};
static std::unordered_map<Ref,std::string> pages,frames;
static std::unordered_map<Ref,Ref> framePages;
static std::unordered_map<Ref,Registration> registrations;
static std::unordered_map<Ref,UserTab> userTabs;
struct FrameState {Ref page,frame;Mutable normalContext;std::string navigationId;int phase=0;std::string nativeIdentity;};
static std::unordered_map<Ref,FrameState> frameStates;
// Browser-only user gestures create a bounded current-document host grant.
// No page/extension JS method can populate this map; navigation/retirement clears it.
struct ActiveTabGrant {Ref mainFrame;std::string navigation,nativeIdentity,principal;};
static std::unordered_map<Ref,std::unordered_map<std::string,ActiveTabGrant>> activeTabGrants;
struct NativeMenuSnapshot {
    Ref page=nullptr,frame=nullptr,mainFrame=nullptr;
    Mutable context=nullptr,mainContext=nullptr;
    std::string token,pageId,frameId,navigation,mainNavigation,document,mainDocument,frameURL,pageURL,json;
    int tabId=0,windowId=0,browserFrameId=-1;
    uint64_t configuration=0,created=0;
};
// One current menu per renderer process, copied strings only. No menu record
// retains a JSC realm or grants document authority. Expiry is checked on use;
// normal native retirement/dismissal/new-menu paths discard the bounded record.
static std::unordered_map<std::string,NativeMenuSnapshot> nativeMenus;
static uint64_t menuConfiguration=0;
static void retireContextMenus(Ref page=nullptr,Ref frame=nullptr);
static bool contextMenusAvailable();
static void contextMenuProposed(Ref page,Ref hit,Ref proposed,Ref* replacement,Ref* userData,const void*);
static void contextMenuMessage(Ref page,const std::string& name,Ref data);
// MAIN has no Document, endpoint, API bootstrap or extension-origin grant.
// Its private trigger lives in the package's isolated world; page JavaScript
// can neither select source bytes nor invoke the native runner. A normal-world
// context is retained only during an execution, never by an idle binding.
struct MainScriptRunner {
    std::string id,bindingId,revision,navigationId,nativeIdentity;
    Ref page=nullptr,frame=nullptr,world=nullptr;Mutable context=nullptr,normalContext=nullptr,function=nullptr;
    std::unordered_set<std::string> executedScripts;
    ~MainScriptRunner(){if(context && function)JSValueUnprotect(context,function);if(context)JSGlobalContextRelease(context);}
};
static std::unordered_map<Mutable,std::unique_ptr<MainScriptRunner>> mainScriptRunners;
static void revokeMainScriptRunners(Ref page,Ref frame=nullptr,const std::string* id=nullptr,Ref world=nullptr);
static void retireFrame(const FrameState& state);
static void cancelAutofill(Ref page,const std::string* operation=nullptr);
static void cancelFormValues(Ref page,const std::string* operation=nullptr);
static void cancelAllFormValues();
struct ScriptTarget {Ref frame;std::string frameId,navigationId,ticket;int browserFrameId;bool started=false,done=false;std::string result,documentId;};
struct ScriptSource {std::string source,url;};
struct ScriptOperation {Ref page;std::string id,operationId,grantId;std::vector<ScriptSource> sources;int phase;bool matchAboutBlank;std::vector<ScriptTarget> targets;};
static std::unordered_map<std::string,ScriptOperation> scriptOperations;
static void pumpScripts(Ref page);
static void cancelScripts(Ref page,Ref frame=nullptr,const std::string* id=nullptr);
static void pumpStyles(Ref page);
static void cancelStyles(Ref page,Ref frame,const std::string* id);
static void cancelStyleOperation(Ref page,const std::string& key);
static size_t styleOperationCount();
static void retireStyles(Ref page,Ref frame,const std::string& navigation);
static void revokeStyles(Ref page,const std::string& id);
static void styleMessage(Ref page,const std::string& name,Ref data);
static Ref scriptCompleted(Ref ctx,Mutable function,Mutable,size_t count,const Ref arguments[],Ref*);
static uint64_t nextToken=0;
// Random, so another web process cannot guess the identifiers of this one.
static const std::string& processToken(){
    static const std::string value=[]{
        unsigned char bytes[16];if(BCryptGenRandom(nullptr,bytes,sizeof(bytes),BCRYPT_USE_SYSTEM_PREFERRED_RNG)<0)throw std::runtime_error("No system random numbers");
        std::string text;for(auto byte:bytes){text+="0123456789abcdef"[byte>>4];text+="0123456789abcdef"[byte&15];}return text+"-";
    }();
    return value;
}
static std::string token(char kind){return processToken()+kind+std::to_string(++nextToken);}
static void appendPreparedScripts(Mutable descriptor);
static bool prepareCreation(Mutable,uint64_t,uint64_t,uint64_t,uint64_t,uint64_t,Ref,Ref,const void*);
static void willInjectCreation(Ref,Ref,Ref,const void*);
static bool bootstrapCreationPage(Ref);
static std::string nativeIdentity(Ref,Ref,bool=false);
static std::string nativeCreationJSON(Ref,Ref,bool=false);
static bool nativeIdentityCurrent(Ref page,Ref frame,const std::string& identity,bool owned=false){try{return !identity.empty() && nativeIdentity(page,frame,owned)==identity;}catch(...){return false;}}
static std::string configuredOwner,configuredOwnerGeneration,configuredGeneration,configuredPlan;
static std::unordered_map<Ref,std::string> nativePageBindings;
static std::unordered_set<Ref> injectingCreationFrames;
static void revokeDocuments(Ref page,Ref frame=nullptr,const std::string* id=nullptr,Ref world=nullptr,bool preserveCached=false,Ref exactWindow=nullptr);
static std::string optionalText(Ref ctx,Mutable source,const char* key);
static bool signalScriptReady(Ref page,Ref frame,const std::string& id,const std::string& navigation,const std::string& documentId,Ref context);
static bool executionReady(Ref page,Ref frame,const std::string& id,const std::string& operation,const std::string& navigation,const std::string& documentId);

template<class T> static void bind(HMODULE module,T& target,const char* name) {
    target=reinterpret_cast<T>(GetProcAddress(module,name));if(!target)throw std::runtime_error(name);
}
static void load() {
    auto wk=GetModuleHandleW(L"WebKit2.dll"),js=GetModuleHandleW(L"JavaScriptCore.dll");
    if(!wk || !js)throw std::runtime_error("Matching engine modules are not loaded");
#define WK(name) bind(wk,name,#name)
    WK(WKBundleSetExtensionPagePreparationCallbackV1);WK(WKExtensionPagePreparationSetLoaderClientV1);WK(WKExtensionPagePreparationAddUserScriptV1);
    WK(WKBundlePageCopyExtensionCreationBindingV1);WK(WKBundlePageRetireExtensionCreationBindingV1);WK(WKBundleFrameCopyExtensionDocumentProvenanceV1);WK(WKBundleFrameCopyExtensionCurrentDocumentIdentityV2);
    WK(WKBundleSetClient);WK(WKBundlePageSetPageLoaderClient);WK(WKBundleFrameIsMainFrame);WK(WKBundleFrameCopyURL);WK(WKURLCopyString);
    WK(WKBundleDOMWindowExtensionCreate);WK(WKBundleDOMWindowExtensionGetFrame);WK(WKBundleDOMWindowExtensionGetScriptWorld);
    WK(WKBundleFrameForJavaScriptContext);WK(WKBundleFrameGetJavaScriptContextForWorld);WK(WKBundleScriptWorldCreateWorld);WK(WKBundleScriptWorldNormalWorld);
    WKBundleScriptWorldExposeClosedShadowRootsForExtensions=reinterpret_cast<decltype(WKBundleScriptWorldExposeClosedShadowRootsForExtensions)>(GetProcAddress(wk,"WKBundleScriptWorldExposeClosedShadowRootsForExtensions"));
    WK(WKBundleFrameCopyChildFrames);WK(WKBundleFrameGetParentFrame);WK(WKBundleFrameCopySecurityOrigin);WK(WKSecurityOriginCopyToString);WK(WKBundlePageGetMainFrame);WK(WKArrayGetSize);WK(WKArrayGetItemAtIndex);
    WK(WKBundleFrameGetFrameLoadState);
    WK(WKBundleFrameGetPage);
    WK(WKBundleIsProcessingUserGesture);
    WKBundleFrameCopyExtensionStyleDocumentIdentifierV1=reinterpret_cast<decltype(WKBundleFrameCopyExtensionStyleDocumentIdentifierV1)>(GetProcAddress(wk,"WKBundleFrameCopyExtensionStyleDocumentIdentifierV1"));
    WKBundleFrameAddExtensionStyleSheetV1=reinterpret_cast<decltype(WKBundleFrameAddExtensionStyleSheetV1)>(GetProcAddress(wk,"WKBundleFrameAddExtensionStyleSheetV1"));
    WKBundleFrameRemoveExtensionStyleSheetV1=reinterpret_cast<decltype(WKBundleFrameRemoveExtensionStyleSheetV1)>(GetProcAddress(wk,"WKBundleFrameRemoveExtensionStyleSheetV1"));
#define MENU(name) name=reinterpret_cast<decltype(name)>(GetProcAddress(wk,#name))
    MENU(WKBundleFrameGetJavaScriptWrapperForNodeForWorld);MENU(WKBundlePageSetContextMenuClient);MENU(WKBundleHitTestResultCopyNodeHandle);MENU(WKBundleNodeHandleCopyDocument);MENU(WKBundleNodeHandleCopyOwningDocumentFrame);
    MENU(WKBundleHitTestResultCopyAbsoluteLinkURL);MENU(WKBundleHitTestResultCopyAbsoluteImageURL);MENU(WKBundleHitTestResultCopyAbsoluteMediaURL);MENU(WKBundleHitTestResultCopyLinkLabel);
    MENU(WKBundleHitTestResultGetMediaType);MENU(WKBundleHitTestResultGetIsSelected);MENU(WKDictionaryCreate);
#undef MENU
    WK(WKBundlePageAddUserScriptInWorld);WK(WKBundlePageRemoveAllUserContent);
    WK(WKBundlePostSynchronousMessage);WK(WKBundlePostMessage);WK(WKStringCreateWithUTF8CString);WK(WKStringGetMaximumUTF8CStringSize);
    WK(WKBundlePagePostMessage);
    WKBundlePagePostExtensionSynchronousMessageV2=reinterpret_cast<decltype(WKBundlePagePostExtensionSynchronousMessageV2)>(GetProcAddress(wk,"WKBundlePagePostExtensionSynchronousMessageV2"));
    WKBundleFramePostContentExtensionSynchronousMessageV1=reinterpret_cast<decltype(WKBundleFramePostContentExtensionSynchronousMessageV1)>(GetProcAddress(wk,"WKBundleFramePostContentExtensionSynchronousMessageV1"));
    WK(WKStringGetUTF8CString);WK(WKStringGetTypeID);WK(WKGetTypeID);WK(WKRelease);WK(WKRetain);
    WK(WKDataGetTypeID);WK(WKDataGetSize);WK(WKDataGetBytes);
#undef WK
#define JS(name) bind(js,name,#name)
    JS(JSGlobalContextCreate);JS(JSGlobalContextRelease);JS(JSGlobalContextRetain);JS(JSContextGetGlobalObject);JS(JSStringCreateWithUTF8CString);JS(JSStringRelease);
    JS(JSStringCreateWithCharacters);
    JS(JSStringGetMaximumUTF8CStringSize);JS(JSStringGetUTF8CString);JS(JSValueMakeFromJSONString);JS(JSValueCreateJSONString);JS(JSValueToObject);JS(JSValueToStringCopy);
    JS(JSValueToNumber);JS(JSValueMakeString);JS(JSValueMakeBoolean);JS(JSValueToBoolean);JS(JSValueGetType);JS(JSObjectGetProperty);JS(JSObjectGetPropertyAtIndex);JS(JSObjectSetProperty);
    JS(JSValueProtect);JS(JSValueUnprotect);
    JS(JSObjectMakeFunctionWithCallback);JS(JSObjectCallAsFunction);JS(JSEvaluateScript);
    JS(JSContextGetGroup);JS(JSContextGroupCreate);JS(JSContextGroupRelease);JS(JSGlobalContextCreateInGroup);JS(JSObjectMakeArray);JS(JSObjectMakeError);JS(JSObjectCopyPropertyNames);
    JS(JSPropertyNameArrayGetCount);JS(JSPropertyNameArrayGetNameAtIndex);JS(JSPropertyNameArrayRelease);
#undef JS
    // Optional as a pair: older engines retain the existing per-call locking.
    JSLock=reinterpret_cast<decltype(JSLock)>(GetProcAddress(js,"JSLock"));
    JSUnlock=reinterpret_cast<decltype(JSUnlock)>(GetProcAddress(js,"JSUnlock"));
    if(!JSLock || !JSUnlock){JSLock=nullptr;JSUnlock=nullptr;}
}
static std::string wkText(Ref value) {
    if(!value || WKGetTypeID(value)!=WKStringGetTypeID())throw std::runtime_error("Expected WKString");
    auto size=WKStringGetMaximumUTF8CStringSize(value);if(size>64*1024*1024)throw std::runtime_error("Oversized native string");
    std::string result(size,'\0');auto used=WKStringGetUTF8CString(value,result.data(),size);result.resize(used ? used-1 : 0);return result;
}
static std::string jsText(Ref value) {
    auto size=JSStringGetMaximumUTF8CStringSize(value);if(size>32*1024*1024)throw std::runtime_error("Oversized JS string");
    std::string result(size,'\0');auto used=JSStringGetUTF8CString(value,result.data(),size);result.resize(used ? used-1 : 0);return result;
}
static std::string valueText(Ref ctx,Ref value) {
    Ref error=nullptr;auto text=JSValueToStringCopy(ctx,value,&error);if(error || !text)throw std::runtime_error("Invalid string");
    auto result=jsText(text);JSStringRelease(text);return result;
}
static Ref property(Ref ctx,Mutable object,const char* key) {
    auto name=JSStringCreateWithUTF8CString(key);Ref error=nullptr;auto value=JSObjectGetProperty(ctx,object,name,&error);JSStringRelease(name);
    if(error)throw std::runtime_error("Invalid config property");return value;
}
static Mutable object(Ref ctx,Ref value) {Ref error=nullptr;auto result=JSValueToObject(ctx,value,&error);if(error || !result)throw std::runtime_error("Invalid config object");return result;}
static unsigned length(Ref ctx,Mutable array,unsigned maximum) {
    Ref error=nullptr;auto number=JSValueToNumber(ctx,property(ctx,array,"length"),&error);
    if(error || !(number>=0 && number<=maximum) || number!=static_cast<unsigned>(number))throw std::runtime_error("Invalid config array");return static_cast<unsigned>(number);
}
static std::vector<std::string> strings(Ref ctx,Mutable parent,const char* name) {
    auto value=property(ctx,parent,name);if(JSValueGetType(ctx,value)==0)return {};
    auto array=object(ctx,value);auto count=length(ctx,array,256);std::vector<std::string> result;
    for(unsigned i=0;i<count;i++)result.push_back(valueText(ctx,JSObjectGetPropertyAtIndex(ctx,array,i,nullptr)));return result;
}
static std::string quote(const std::string& value) {
    std::string result="\"";static const char* digits="0123456789abcdef";
    for(auto item:value){auto c=static_cast<unsigned char>(item);if(c=='"' || c=='\\'){result+='\\';result+=c;}else if(c<32){result+="\\u00";result+=digits[c>>4];result+=digits[c&15];}else result+=c;}
    return result+'"';
}
static void status(const std::string& message) {
    auto name=WKStringCreateWithUTF8CString("FluentExtensions.Status"),body=WKStringCreateWithUTF8CString(message.c_str());
    WKBundlePostMessage(bundle,name,body);WKRelease(body);WKRelease(name);
}
static bool sameWorldConfiguration(const Extension& old,const Extension& next){
    // Runtime registration additions preserve existing isolated endpoints.
    // A manifest world's change instead replaces its physical world/bindings.
    auto layout=[](const Extension& extension){std::vector<std::pair<std::string,std::string>> result;for(auto& script:extension.scripts)if(script.registrationId.empty())result.emplace_back(script.key,script.world);return result;};
    return old.id==next.id && old.localeJson==next.localeJson && old.hostMatches==next.hostMatches && old.dynamicScripts==next.dynamicScripts && old.registeredScripts==next.registeredScripts && old.styleSheets==next.styleSheets && old.activeTab==next.activeTab && layout(old)==layout(next);
}
static bool sameMainScripts(const Extension& old,const Extension& next){
    auto selected=[](const Extension& extension){std::vector<Script> result;for(auto& script:extension.scripts)if(script.world=="MAIN")result.push_back(script);return result;};
    return selected(old)==selected(next);
}

// Native identity numbers remain decimal strings end to end, never JSC Number.
static std::string creationUnsigned(Ref parser,Mutable root,const char* key,bool positive=true){
    auto value=property(parser,root,key);if(JSValueGetType(parser,value)!=4)throw std::runtime_error("Native identity must be a string");
    auto result=valueText(parser,value);if(result.empty() || result.size()>20 || (result.size()>1 && result[0]=='0'))throw std::runtime_error("Invalid native identity");
    uint64_t number=0;for(auto ch:result){if(ch<'0' || ch>'9' || number>(std::numeric_limits<uint64_t>::max()-(ch-'0'))/10)throw std::runtime_error("Native identity overflow");number=number*10+(ch-'0');}
    if(positive && !number)throw std::runtime_error("Missing native identity");return result;
}
// A single native callback repeatedly validates creator JSON. Creating a JSC
// context without a group creates an entire VM each time. Share only a private
// VM for this callback and its synchronous reentries; each parse still gets a
// fresh global realm, never an extension/page realm. Thread-local scope keeps
// groups off other threads; the outer scope releases its group after all parser
// contexts, so no process-lifetime VM or document/credential UI is retained.
static thread_local Ref activeParserGroup=nullptr;
class NativeParserGroupScope {
    Ref previous=activeParserGroup,owned=nullptr;
public:
    NativeParserGroupScope(){if(!previous){owned=JSContextGroupCreate();if(!owned)throw std::runtime_error("No private parser group");activeParserGroup=owned;}}
    ~NativeParserGroupScope(){activeParserGroup=previous;if(owned)JSContextGroupRelease(owned);}
    NativeParserGroupScope(const NativeParserGroupScope&)=delete;
    NativeParserGroupScope& operator=(const NativeParserGroupScope&)=delete;
};
static Mutable createNativeParserContext(){
    auto context=activeParserGroup?JSGlobalContextCreateInGroup(activeParserGroup,nullptr):JSGlobalContextCreate(nullptr);
    if(!context)throw std::runtime_error("No private JSON parser");return context;
}
// Event delivery may reenter bridge/identity parsing in the same private VM.
// Root its JSON explicitly, and retain its realm until unprotect even on the
// existing early-return/manual-context-release paths.
class NativeParserValueRoot {
    Mutable context;Ref value;
public:
    NativeParserValueRoot(Mutable context,Ref value):context(JSGlobalContextRetain(context)),value(value){if(value)JSValueProtect(context,value);}
    ~NativeParserValueRoot(){if(value)JSValueUnprotect(context,value);JSGlobalContextRelease(context);}
    NativeParserValueRoot(const NativeParserValueRoot&)=delete;
    NativeParserValueRoot& operator=(const NativeParserValueRoot&)=delete;
};
struct CreationParser{
    Mutable context=nullptr,root=nullptr;
    explicit CreationParser(const std::string& json){context=createNativeParserContext();auto source=JSStringCreateWithUTF8CString(json.c_str());auto parsed=JSValueMakeFromJSONString(context,source);JSStringRelease(source);if(!parsed){JSGlobalContextRelease(context);context=nullptr;throw std::runtime_error("Invalid native identity JSON");}try{root=object(context,parsed);JSValueProtect(context,root);}catch(...){JSGlobalContextRelease(context);context=nullptr;throw;}}
    ~CreationParser(){if(context){if(root)JSValueUnprotect(context,root);JSGlobalContextRelease(context);}}
};
// CreationParser owns plain JSON in a fresh, private realm with no JSClass.
// Its recursive API lock amortizes only JSON reads; never hold it across WK
// calls, event delivery or script evaluation. Declare after the parser so the
// lock releases before the parser unprotects values and releases its context.
class NativeJSONReadLock {
    Ref context;
public:
    explicit NativeJSONReadLock(const CreationParser& parser):context(JSLock && JSUnlock?parser.context:nullptr){if(context)JSLock(context);}
    ~NativeJSONReadLock(){if(context)JSUnlock(context);}
    NativeJSONReadLock(const NativeJSONReadLock&)=delete;
    NativeJSONReadLock& operator=(const NativeJSONReadLock&)=delete;
};
static std::string creationOwner(Ref parser,Mutable root){auto value=property(parser,root,"owner");if(JSValueGetType(parser,value)!=4)throw std::runtime_error("Missing native owner");auto result=valueText(parser,value);if(result.empty() || result.size()>256)throw std::runtime_error("Invalid native owner");return result;}
static void requireCurrentCreationOwner(Ref parser,Mutable root){
    if(creationOwner(parser,root)!=configuredOwner || creationUnsigned(parser,root,"ownerGeneration")!=configuredOwnerGeneration || creationUnsigned(parser,root,"configurationGeneration")!=configuredGeneration)throw std::runtime_error("Native creation configuration was replaced");
}
static std::string nativeCreationJSON(Ref page,Ref frame,bool owned){
    auto value=owned?WKBundleFrameCopyExtensionCurrentDocumentIdentityV2(frame):WKBundleFrameCopyExtensionDocumentProvenanceV1(frame);
    if(!value)throw std::runtime_error("Current native document is not admitted");std::string json;try{json=wkText(value);}catch(...){WKRelease(value);throw;}WKRelease(value);
    if(json.size()>65536)throw std::runtime_error("Native identity exceeds bound");CreationParser parser(json);
    {NativeJSONReadLock lock(parser);requireCurrentCreationOwner(parser.context,parser.root);}
    if(WKBundleFrameGetPage(frame)!=page)throw std::runtime_error("Native frame changed page");
    {
        NativeJSONReadLock lock(parser);
        for(auto key:{"nativePageProxyId","targetPageId","targetFrameId","targetDocumentProcessId","targetGeneration"})creationUnsigned(parser.context,parser.root,key);
        auto document=optionalText(parser.context,parser.root,"targetDocumentId");if(document.empty() || document.size()>128)throw std::runtime_error("Missing native DocumentIdentifier");
        if(owned){Ref error=nullptr;auto role=property(parser.context,parser.root,"role");if(JSValueGetType(parser.context,role)!=3 || JSValueToNumber(parser.context,role,&error)!=1 || error)throw std::runtime_error("Owned page lacks excluded native creation role");}
    }
    if(!owned){if(json.empty() || json.back()!='}')throw std::runtime_error("Invalid native object");json.pop_back();json+=",\"role\":2}";}
    return json;
}
static std::string nativeIdentity(Ref page,Ref frame,bool owned){
    CreationParser parser(nativeCreationJSON(page,frame,owned));NativeJSONReadLock lock(parser);std::string result=creationOwner(parser.context,parser.root);
    for(auto key:{"ownerGeneration","configurationGeneration","nativePageProxyId","targetPageId","targetFrameId","targetDocumentProcessId","targetGeneration"})result+='\n'+creationUnsigned(parser.context,parser.root,key);
    return result+'\n'+optionalText(parser.context,parser.root,"targetDocumentId");
}
static bool ownedRegistrationCurrent(Ref page,Ref frame,const Registration& record){
    try {
        // Pre-navigation RegisterPage is pending trusted UI metadata: an initial
        // blank has no V2 HTTP Document identity. No endpoint is admitted until
        // this current role1 identity agrees with its pre-view logical IDs.
        CreationParser parser(nativeCreationJSON(page,frame,true));
        return creationUnsigned(parser.context,parser.root,"tabId",false)==std::to_string(std::max(0,record.tabId))
            && creationUnsigned(parser.context,parser.root,"windowId",false)==std::to_string(std::max(0,record.windowId));
    }catch(...){return false;}
}
static bool bootstrapCreationPage(Ref page){
    auto value=WKBundlePageCopyExtensionCreationBindingV1(page);if(!value)return false;std::string json;try{json=wkText(value);}catch(...){WKRelease(value);throw;}WKRelease(value);CreationParser parser(json);std::string tab,window;
    {NativeJSONReadLock lock(parser);requireCurrentCreationOwner(parser.context,parser.root);tab=creationUnsigned(parser.context,parser.root,"tabId");window=creationUnsigned(parser.context,parser.root,"windowId");}
    const auto tabNumber=std::stoull(tab),windowNumber=std::stoull(window);if(tabNumber>std::numeric_limits<int>::max() || windowNumber!=1 || registrations.count(page))throw std::runtime_error("Invalid ordinary native tab binding");
    if(auto previous=nativePageBindings.find(page);previous!=nativePageBindings.end() && previous->second!=json)throw std::runtime_error("Native page binding changed in place");
    if(!pages.count(page))pages[page]=token('p');nativePageBindings[page]=json;
    if(auto previous=userTabs.find(page);previous!=userTabs.end() && (previous->second.tabId!=static_cast<int>(tabNumber) || previous->second.windowId!=1))throw std::runtime_error("Late registration cannot relabel initial binding");
    userTabs.try_emplace(page,UserTab{static_cast<int>(tabNumber),1,0,{}});return true;
}

static void configure(Ref data) {
    const auto incomingPlan=wkText(data);if(incomingPlan==configuredPlan)return;
    if(!nativePageBindings.empty())throw std::runtime_error("Native pages must retire before configuration replacement");
    CreationParser incoming(incomingPlan);auto creation=object(incoming.context,property(incoming.context,incoming.root,"creation"));
    Ref abiError=nullptr;auto abiValue=property(incoming.context,creation,"abi");if(JSValueGetType(incoming.context,abiValue)!=3 || JSValueToNumber(incoming.context,abiValue,&abiError)!=1 || abiError)throw std::runtime_error("Unsupported native creation plan ABI");
    const auto incomingOwner=creationOwner(incoming.context,creation),incomingOwnerGeneration=creationUnsigned(incoming.context,creation,"ownerGeneration"),incomingGeneration=creationUnsigned(incoming.context,creation,"configurationGeneration");
    resetRequestInterests();cancelAllFormValues();activeTabGrants.clear();
    retireContextMenus();++menuConfiguration;
    auto json=wkText(data);auto ctx=JSGlobalContextCreate(nullptr);if(!ctx)throw std::runtime_error("No config parser");
    std::vector<Extension> next;
    try {
        auto source=JSStringCreateWithUTF8CString(json.c_str());auto parsed=JSValueMakeFromJSONString(ctx,source);JSStringRelease(source);if(!parsed)throw std::runtime_error("Invalid configuration JSON");
        auto root=object(ctx,parsed);auto array=object(ctx,property(ctx,root,"extensions"));auto count=length(ctx,array,64);
        for(unsigned i=0;i<count;i++) {
            auto entry=object(ctx,JSObjectGetPropertyAtIndex(ctx,array,i,nullptr));Extension extension{valueText(ctx,property(ctx,entry,"id")),nullptr,{},"{}",{},false};
            extension.hostMatches=strings(ctx,entry,"hostMatches");if(JSValueGetType(ctx,property(ctx,entry,"optionalHostMatches"))!=0)extension.optionalHostMatches=strings(ctx,entry,"optionalHostMatches");extension.dynamicScripts=JSValueToBoolean(ctx,property(ctx,entry,"dynamicScripts"));extension.registeredScripts=JSValueToBoolean(ctx,property(ctx,entry,"registeredScripts"));extension.styleSheets=JSValueToBoolean(ctx,property(ctx,entry,"styleSheets"));
            extension.contextMenus=JSValueToBoolean(ctx,property(ctx,entry,"contextMenus"));
            extension.activeTab=JSValueToBoolean(ctx,property(ctx,entry,"activeTab"));
            auto locale=property(ctx,entry,"locale");
            if(JSValueGetType(ctx,locale)!=0){Ref error=nullptr;auto serialized=JSValueCreateJSONString(ctx,locale,0,&error);if(error || !serialized)throw std::runtime_error("Invalid locale configuration");extension.localeJson=jsText(serialized);JSStringRelease(serialized);if(extension.localeJson.size()>1024*1024)throw std::runtime_error("Oversized locale configuration");}
            auto scripts=object(ctx,property(ctx,entry,"scripts"));auto scriptCount=length(ctx,scripts,64);
            std::unordered_set<std::string> keys;
            for(unsigned n=0;n<scriptCount;n++){
                auto script=object(ctx,JSObjectGetPropertyAtIndex(ctx,scripts,n,nullptr));
                Script item{strings(ctx,script,"matches"),strings(ctx,script,"js"),strings(ctx,script,"css"),strings(ctx,script,"excludeMatches"),strings(ctx,script,"includeGlobs"),strings(ctx,script,"excludeGlobs"),valueText(ctx,property(ctx,script,"runAt")),JSValueToBoolean(ctx,property(ctx,script,"allFrames")),optionalText(ctx,script,"key"),optionalText(ctx,script,"registrationId"),JSValueToBoolean(ctx,property(ctx,script,"matchAboutBlank"))};
                auto world=property(ctx,script,"world");
                if(JSValueGetType(ctx,world)!=0){if(JSValueGetType(ctx,world)!=4)throw std::runtime_error("Invalid content-script world");item.world=valueText(ctx,world);}
                if((item.world!="ISOLATED" && item.world!="MAIN") || (item.world=="MAIN" && !item.registrationId.empty()))throw std::runtime_error("Invalid or unsupported content-script world");
                if(item.key.empty())item.key="manifest:"+std::to_string(n);
                if(item.key.size()>128 || !keys.insert(item.key).second || (!item.registrationId.empty() && (!extension.registeredScripts || item.registrationId.size()>64)))throw std::runtime_error("Invalid or unsupported content-script registration");
                extension.scripts.push_back(std::move(item));
            }
            // Updating future injections must not revoke a live background or
            // content world. Script keys, not shifting vector indices, select
            // delayed wrappers. Permission/locale/capability changes still
            // replace authority; disable removes the extension entirely.
            extension.mainRevision=token('m');
            for(auto& old:extensions)if(sameWorldConfiguration(old,extension)){extension.world=WKRetain(old.world);if(sameMainScripts(old,extension))extension.mainRevision=old.mainRevision;break;}
            if(!extension.world)extension.world=WKBundleScriptWorldCreateWorld();if(!extension.world)throw std::runtime_error("No isolated world");
            // Expose the native Firefox-style getter only in this extension's
            // isolated world, before any of its DOM contexts are constructed.
            // Never change the normal page world or ordinary shadowRoot getter.
            if(extension.world==WKBundleScriptWorldNormalWorld())throw std::runtime_error("Extension scripts require an isolated world");
            if(WKBundleScriptWorldExposeClosedShadowRootsForExtensions)WKBundleScriptWorldExposeClosedShadowRootsForExtensions(extension.world);
            next.push_back(std::move(extension));
        }
    }catch(...){for(auto& extension:next)if(extension.world)WKRelease(extension.world);JSGlobalContextRelease(ctx);throw;}
    JSGlobalContextRelease(ctx);
    std::vector<Ref> livePages;for(const auto& page:pages)livePages.push_back(page.first);
    for(auto& old:extensions)if(!std::any_of(next.begin(),next.end(),[&](const Extension& current){return current.id==old.id && current.world==old.world;}))for(auto page:livePages){revokeStyles(page,old.id);cancelScripts(page,nullptr,&old.id);revokeDocuments(page,nullptr,&old.id);}
    extensions.swap(next);
    configuredOwner=incomingOwner;configuredOwnerGeneration=incomingOwnerGeneration;configuredGeneration=incomingGeneration;configuredPlan=incomingPlan;
    // Changed source/filter configuration invalidates pending MAIN triggers
    // even when the isolated world can otherwise be retained.
    for(auto item=mainScriptRunners.begin();item!=mainScriptRunners.end();){auto& binding=*item->second;auto current=std::find_if(extensions.begin(),extensions.end(),[&](const Extension& extension){return extension.id==binding.id && extension.world==binding.world && extension.mainRevision==binding.revision;});if(current==extensions.end())item=mainScriptRunners.erase(item);else ++item;}
    for(auto& old:next)WKRelease(old.world);
    // Late Configure never manufactures an initial script opportunity. Pages
    // from the retired plan remain unbound and require explicit recreation.
    status("Configured isolated content-script host: "+std::to_string(extensions.size())+" enabled extension(s)");
}
static std::wstring wide(const std::string& text) {
    auto count=MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,text.data(),static_cast<int>(text.size()),nullptr,0);if(!count)return {};
    std::wstring result(count,L'\0');MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,text.data(),static_cast<int>(text.size()),result.data(),count);return result;
}
static bool wildcard(const std::wstring& pattern,const std::wstring& value,bool question=false) {
    size_t p=0,v=0,star=std::wstring::npos,retry=0;
    while(v<value.size()){if(p<pattern.size() && (pattern[p]==value[v] || (question && pattern[p]==L'?'))){p++;v++;}else if(p<pattern.size() && pattern[p]==L'*'){star=p++;retry=v;}else if(star!=std::wstring::npos){p=star+1;v=++retry;}else return false;}
    while(p<pattern.size() && pattern[p]==L'*')p++;return p==pattern.size();
}
static bool matches(const std::string& pattern,const std::string& url) {
    auto address=wide(url);if(address.empty() || address.size()>65536)return false;
    URL_COMPONENTS parts{};parts.dwStructSize=sizeof(parts);parts.dwSchemeLength=parts.dwHostNameLength=parts.dwUrlPathLength=parts.dwExtraInfoLength=static_cast<DWORD>(-1);
    if(!WinHttpCrackUrl(address.c_str(),static_cast<DWORD>(address.size()),0,&parts) || (parts.nScheme!=INTERNET_SCHEME_HTTP && parts.nScheme!=INTERNET_SCHEME_HTTPS))return false;
    if(pattern=="<all_urls>")return true;
    auto p=wide(pattern);auto split=p.find(L"://");if(split==std::wstring::npos)return false;auto scheme=p.substr(0,split);auto rest=p.substr(split+3);auto slash=rest.find(L'/');if(slash==std::wstring::npos)return false;
    if(scheme!=L"*" && scheme!=std::wstring(parts.lpszScheme,parts.dwSchemeLength))return false;
    auto host=rest.substr(0,slash),actual=std::wstring(parts.lpszHostName,parts.dwHostNameLength);
    if(actual.find(L':')!=std::wstring::npos && actual.front()!=L'[')actual=L"["+actual+L"]";
    std::transform(host.begin(),host.end(),host.begin(),towlower);std::transform(actual.begin(),actual.end(),actual.begin(),towlower);
    if(host!=L"*" && host!=actual){if(host.rfind(L"*.",0)!=0)return false;auto suffix=host.substr(1);if(actual!=host.substr(2) && (actual.size()<=suffix.size() || actual.compare(actual.size()-suffix.size(),suffix.size(),suffix)!=0))return false;}
    auto path=std::wstring(parts.lpszUrlPath,parts.dwUrlPathLength);if(path.empty())path=L"/";
    if(parts.dwExtraInfoLength){auto extra=std::wstring(parts.lpszExtraInfo,parts.dwExtraInfoLength);auto hash=extra.find(L'#');path+=extra.substr(0,hash);}
    return wildcard(rest.substr(slash),path);
}
static std::string frameUrl(Ref frame) {auto url=WKBundleFrameCopyURL(frame);if(!url)return {};auto text=WKURLCopyString(url);WKRelease(url);auto result=wkText(text);WKRelease(text);return result.empty()?"about:blank":result;}
static bool scriptMatches(const Script& script,const std::string& url,bool mainFrame) {
    if(!mainFrame && !script.allFrames)return false;
    auto match=[&](const std::string& pattern){return matches(pattern,url);};auto glob=[&](const std::string& pattern){return wildcard(wide(pattern),wide(url),true);};
    return std::any_of(script.matches.begin(),script.matches.end(),match) && !std::any_of(script.excludeMatches.begin(),script.excludeMatches.end(),match)
        && (script.includeGlobs.empty() || std::any_of(script.includeGlobs.begin(),script.includeGlobs.end(),glob)) && !std::any_of(script.excludeGlobs.begin(),script.excludeGlobs.end(),glob);
}
static Extension* extensionFor(const std::string& id){for(auto& extension:extensions)if(extension.id==id)return &extension;return nullptr;}
static bool declaredHostAllowed(const Extension& extension,const std::string& url){auto accepts=[&](const std::string& pattern){return matches(pattern,url);};return std::any_of(extension.hostMatches.begin(),extension.hostMatches.end(),accepts) || std::any_of(extension.optionalHostMatches.begin(),extension.optionalHostMatches.end(),accepts);}
static bool activeTabAllowed(const Extension&,Ref);
static bool frameHostAllowed(const Extension& extension,Ref frame,const std::string& url){return declaredHostAllowed(extension,url) || activeTabAllowed(extension,frame);}
static bool hostAllowed(const Extension& extension,Ref frame,const std::string& url){return extension.dynamicScripts && frameHostAllowed(extension,frame,url);}
static std::string origin(Ref frame){auto value=WKBundleFrameCopySecurityOrigin(frame);if(!value)return {};auto text=WKSecurityOriginCopyToString(value);WKRelease(value);if(!text)return {};auto result=wkText(text);WKRelease(text);return result;}
static bool activeTabAllowed(const Extension& extension,Ref frame){
    try{
        if(!extension.activeTab || !frame)return false;auto page=WKBundleFrameGetPage(frame);
        auto grants=activeTabGrants.find(page);if(grants==activeTabGrants.end() || registrations.count(page) || !userTabs.count(page))return false;
        auto found=grants->second.find(extension.id);if(found==grants->second.end())return false;const auto& grant=found->second;
        auto main=WKBundlePageGetMainFrame(page);auto state=frameStates.find(main),target=frameStates.find(frame);
        return main==grant.mainFrame && state!=frameStates.end() && target!=frameStates.end() && state->second.page==page && target->second.page==page
            && state->second.navigationId==grant.navigation && state->second.nativeIdentity==grant.nativeIdentity
            && nativeIdentityCurrent(page,main,grant.nativeIdentity) && nativeIdentityCurrent(page,frame,target->second.nativeIdentity)
            && origin(main)==grant.principal && origin(frame)==grant.principal;
    }catch(...){return false;}
}
static void grantActiveTab(Ref page,Ref data){
    CreationParser parser(wkText(data));auto id=optionalText(parser.context,parser.root,"id"),url=optionalText(parser.context,parser.root,"url");
    auto extension=extensionFor(id);
    if(!extension || !extension->activeTab || id.empty() || id.size()>128 || id.find('\0')!=std::string::npos || url.empty() || url.size()>65536 || url.find('\0')!=std::string::npos
        || !matches("<all_urls>",url) || registrations.count(page) || !userTabs.count(page) || !nativePageBindings.count(page))throw std::runtime_error("Active-tab gesture target unavailable");
    auto main=WKBundlePageGetMainFrame(page);auto state=frameStates.find(main);
    if(!main || state==frameStates.end() || state->second.page!=page || frameUrl(main)!=url || !nativeIdentityCurrent(page,main,state->second.nativeIdentity))throw std::runtime_error("Active-tab gesture document changed");
    auto principal=origin(main);if(principal.empty() || principal=="null")throw std::runtime_error("Active-tab gesture needs an ordinary origin");
    size_t total=0;for(auto& pair:activeTabGrants)total+=pair.second.size();
    if(total>=1024 && (!activeTabGrants.count(page) || !activeTabGrants.at(page).count(id)))throw std::runtime_error("Active-tab gesture quota reached");
    activeTabGrants[page][id]=ActiveTabGrant{main,state->second.navigationId,state->second.nativeIdentity,principal};
}
static std::string effectiveUrl(Ref frame,bool about,unsigned depth=0){
    (void)depth;auto page=WKBundleFrameGetPage(frame);CreationParser parser(nativeCreationJSON(page,frame,false));
    const auto actual=optionalText(parser.context,parser.root,"actualURL"),effective=optionalText(parser.context,parser.root,"effectiveURL");
    if(actual.rfind("http://",0)==0 || actual.rfind("https://",0)==0)return actual;
    if(!about || effective.empty())throw std::runtime_error("Blank matching requires an admitted immutable native creator");return effective;
}
static bool matchesFrame(const Script& script,Ref frame,const Extension& extension){
    try {
        // Static manifest behavior stays separate from a host-permission grant.
        // Registered scripts require a real nonopaque principal, including the
        // verified inherited principal for an opted-in embedded about document.
        auto url=effectiveUrl(frame,script.matchAboutBlank);
        return scriptMatches(script,url,WKBundleFrameIsMainFrame(frame)) && (script.registrationId.empty() || extension.registeredScripts && declaredHostAllowed(extension,url));
    }catch(...){return false;}
}
static const Script* scriptFor(const Extension& extension,Ref ctx,Ref selector){
    if(JSValueGetType(ctx,selector)==4){auto key=valueText(ctx,selector);for(auto& script:extension.scripts)if(script.key==key)return &script;return nullptr;}
    // Numeric selectors remain private backward compatibility for the earlier
    // adapter test bridge. Published wrappers always use stable opaque keys.
    Ref error=nullptr;auto index=JSValueToNumber(ctx,selector,&error);
    return !error && index>=0 && index<extension.scripts.size() && index==static_cast<unsigned>(index)?&extension.scripts[static_cast<unsigned>(index)]:nullptr;
}
static void identifyFrame(Ref page,Ref frame){
    if(!frames.count(frame))frames[frame]=token('f');
    framePages[frame]=page;
    auto tab=userTabs.find(page);if(tab==userTabs.end())throw std::runtime_error("Injection requires a registered user tab");
    if(!WKBundleFrameIsMainFrame(frame) && !tab->second.childFrames.count(frame)){
        if(tab->second.nextFrame==std::numeric_limits<int>::max())throw std::runtime_error("Frame identifier limit");tab->second.childFrames[frame]=++tab->second.nextFrame;
    }
}
static FrameState& trackFrame(Ref page,Ref frame,bool clearedGlobal=false){
    FrameLease frameLease(frame);auto identity=nativeIdentity(page,frame);
    auto context=WKBundleFrameGetJavaScriptContextForWorld(frame,WKBundleScriptWorldNormalWorld());if(!context)throw std::runtime_error("Remote or inaccessible frame");
    // The context getter can reenter; never record a frame that was removed.
    if(WKBundleFrameGetPage(frame)!=page)throw std::runtime_error("Frame was removed");
    auto found=frameStates.find(frame);
    if(found==frameStates.end() || clearedGlobal || found->second.normalContext!=context || found->second.nativeIdentity!=identity){
        if(found!=frameStates.end())retireFrame(found->second);
        cancelScripts(page,frame);frameStates.insert_or_assign(frame,FrameState{page,frame,context,token('n'),WKBundleFrameGetFrameLoadState(frame)==2 ? 2 : 0,identity});
    }
    identifyFrame(page,frame);return frameStates.at(frame);
}
static bool authorized(Document& document,Ref ctx) {
    // Cached realms remain native-owned, but are never callable while sealed.
    // Reconnection does not bypass the original identity/current-context checks.
    if(document.cachedWindow)return false;
    // A frame can clear its normal and isolated globals in different orders.
    // Keep each world binding until THAT world is replaced, and independently
    // verify it is still the frame's current context on every native call. The
    // context getter may create/clear a new world and revoke this old document;
    // copy identity first and never access the old record after that callback.
    const auto expectedFrame=document.frame,page=document.page,world=document.world;
    const auto expectedContext=document.context;const auto expectedNativeIdentity=document.nativeIdentity;const auto id=document.id,role=document.role,epoch=document.epoch,grantId=document.grantId,navigationId=document.navigationId,registrationId=document.registrationId;const auto registrationAbout=document.registrationAboutBlank;
    auto frame=WKBundleFrameForJavaScriptContext(ctx);if(frame!=expectedFrame)return false;
    FrameLease frameLease(frame);
    if(!nativeIdentityCurrent(page,frame,expectedNativeIdentity,role!="content"))return false;
    if(WKBundleFrameGetJavaScriptContextForWorld(frame,world)!=expectedContext || !nativeIdentityCurrent(page,frame,expectedNativeIdentity,role!="content"))return false;
    auto extension=extensionFor(id);if(!extension)return false;
    auto url=frameUrl(frame);
    if(role!="content") {
        auto found=registrations.find(page);
        if(found==registrations.end())return false;const auto record=found->second;
        return record.id==id && record.role==role && record.epoch==epoch && url.rfind(record.urlPrefix,0)==0 && ownedRegistrationCurrent(page,frame,record);
    }
    if(registrations.count(page))return false;
    if(!grantId.empty()) {auto state=frameStates.find(frame);if(state!=frameStates.end() && state->second.navigationId==navigationId){try{if(hostAllowed(*extension,frame,effectiveUrl(frame,true)))return true;}catch(...){}}}
    if(!registrationId.empty() && extension->registeredScripts){auto state=frameStates.find(frame);if(state!=frameStates.end() && state->second.navigationId==navigationId){try{if(declaredHostAllowed(*extension,effectiveUrl(frame,registrationAbout)))return true;}catch(...){}}}
    return std::any_of(extension->scripts.begin(),extension->scripts.end(),[&](const Script& script){return script.world=="ISOLATED" && script.registrationId.empty() && matchesFrame(script,frame,*extension);});
}
static std::string endpoint(const Document& doc) {
    const auto page=doc.page,frame=doc.frame;
    const auto id=doc.id,pageId=doc.pageId,frameId=doc.frameId,documentId=doc.documentId,role=doc.role,epoch=doc.epoch,grantId=doc.grantId,registrationId=doc.registrationId,navigationId=doc.navigationId;
    const auto tabId=doc.tabId,windowId=doc.windowId,browserFrameId=doc.browserFrameId;
    auto metadata=doc.nativeMetadata;try{metadata=nativeCreationJSON(page,frame,role!="content");}catch(...){}
    auto extension=extensionFor(id);bool staticAccess=extension && std::any_of(extension->scripts.begin(),extension->scripts.end(),[&](const Script& script){return script.world=="ISOLATED" && script.registrationId.empty() && matchesFrame(script,frame,*extension);});
    auto access=staticAccess?std::string("static"):!grantId.empty()?std::string("dynamic"):!registrationId.empty()?std::string("registered"):std::string("static");std::string effective;try{effective=effectiveUrl(frame,true);}catch(...){}
    return "{\"nativeCreation\":"+metadata+",\"id\":"+quote(id)+",\"pageId\":"+quote(pageId)+",\"frameId\":"+quote(frameId)+",\"documentId\":"+quote(documentId)+",\"role\":"+quote(role)+",\"epoch\":"+quote(epoch)+",\"tabId\":"+std::to_string(tabId)+",\"windowId\":"+std::to_string(windowId)+",\"browserFrameId\":"+std::to_string(browserFrameId)+",\"accessKind\":"+quote(access)+",\"grantId\":"+quote(grantId)+",\"registrationId\":"+quote(registrationId)+",\"navigationId\":"+quote(navigationId)+",\"effectiveUrl\":"+quote(effective)+"}";
}
static void revokeMainScriptRunners(Ref page,Ref frame,const std::string* id,Ref world) {
    for(auto item=mainScriptRunners.begin();item!=mainScriptRunners.end();){auto& binding=*item->second;if(binding.page==page && (!frame || binding.frame==frame) && (!id || binding.id==*id) && (!world || binding.world==world))item=mainScriptRunners.erase(item);else ++item;}
}
template<class Match> static void retireDocuments(Match match) {
    // Detach every record from the live lists before any engine call or release.
    std::vector<std::unique_ptr<Document>> retired;
    for(auto item=documents.begin();item!=documents.end();) {
        if(!match(**item)){++item;continue;}
        auto doc=item->get();for(auto function:{doc->request,doc->match,doc->run,doc->result,doc->registeredRun,doc->views})if(auto found=functions.find(function);found!=functions.end() && found->second==doc)functions.erase(found);
        retired.push_back(std::move(*item));item=documents.erase(item);
    }
    for(auto& doc:retired) {
        auto name=WKStringCreateWithUTF8CString("FluentExtensions.PageGone"),body=WKStringCreateWithUTF8CString(endpoint(*doc).c_str());
        WKBundlePagePostMessage(doc->page,name,body);
        WKRelease(body);WKRelease(name);
    }
}
static void revokeDocuments(Ref page,Ref frame,const std::string* id,Ref world,bool preserveCached,Ref exactWindow) {
    if(!exactWindow)revokeMainScriptRunners(page,frame,id,world);
    retireDocuments([&](const Document& doc){return doc.page==page && (!frame || doc.frame==frame) && (!id || doc.id==*id) && (!world || doc.world==world) && (!preserveCached || !doc.cachedWindow) && (!exactWindow || doc.windowExtension==exactWindow);});
}
static void windowDisconnected(Ref page,Ref extension,const void*) {
    // WebCore calls this only from DOMWindowExtension::suspendForBackForwardCache.
    // No URL, UUID, JS argument or new navigation can manufacture this lease.
    for(auto& doc:documents)if(doc->page==page && doc->windowExtension==extension){
        if(WKBundleDOMWindowExtensionGetFrame(extension)!=doc->frame || WKBundleDOMWindowExtensionGetScriptWorld(extension)!=doc->world){revokeDocuments(page,nullptr,nullptr,nullptr,false,extension);return;}
        doc->cachedWindow=true;return;
    }
}
static void windowReconnected(Ref page,Ref extension,const void*) {
    // The native observer asserts that the exact old DOMWindow was restored to
    // its own frame. Unsealing grants nothing by itself: authorized() still joins
    // the saved generation, actual frame/world/context and current native proof,
    // and the UI separately requires its real back/forward restoration ticket.
    for(auto& doc:documents)if(doc->page==page && doc->windowExtension==extension){
        if(!doc->cachedWindow)return;
        if(WKBundleDOMWindowExtensionGetFrame(extension)!=doc->frame || WKBundleDOMWindowExtensionGetScriptWorld(extension)!=doc->world){revokeDocuments(page,nullptr,nullptr,nullptr,false,extension);return;}
        doc->cachedWindow=false;return;
    }
}
static void windowDestroyed(Ref page,Ref extension,const void*) {
    // Includes cache eviction and ordinary detach/global destruction. Erase all
    // function mappings before releasing this exact observer and retained realm.
    // It must never retire a new Document that happens to reuse the same frame.
    revokeDocuments(page,nullptr,nullptr,nullptr,false,extension);
}
static Ref bridge(Ref ctx,Mutable function,Mutable,size_t count,const Ref arguments[],Ref* exception) {
    try {
        auto found=functions.find(function);if(found==functions.end() || count!=2)throw std::runtime_error("Revoked extension bridge");
        // Never call page/extension-controlled coercion before copying identity.
        // JSON text is a data argument, not a fragment of the native envelope.
        const auto documentToken=found->second->documentId;
        if(JSValueGetType(ctx,arguments[0])!=4 || JSValueGetType(ctx,arguments[1])!=4)throw std::runtime_error("Request arguments must be strings");
        auto method=valueText(ctx,arguments[0]),args=valueText(ctx,arguments[1]);
        if(method.size()>80 || args.size()>1024*1024 || method.find('\0')!=std::string::npos || args.find('\0')!=std::string::npos)throw std::runtime_error("Request exceeds quota or contains a literal NUL");
        NativeParserGroupScope parserGroup;
        struct ParserLease{Mutable context;~ParserLease(){if(context)JSGlobalContextRelease(context);}} parser{createNativeParserContext()};
        if(!parser.context)throw std::runtime_error("No private request parser");
        auto source=JSStringCreateWithUTF8CString(args.c_str());
        auto parsed=JSValueMakeFromJSONString(parser.context,source);JSStringRelease(source);
        Ref parseError=nullptr;auto serialized=parsed?JSValueCreateJSONString(parser.context,parsed,0,&parseError):nullptr;
        if(!serialized || parseError)throw std::runtime_error("Invalid request JSON");
        try{args=jsText(serialized);}catch(...){JSStringRelease(serialized);throw;}JSStringRelease(serialized);
        if(args.size()>1024*1024 || args.find('\0')!=std::string::npos)throw std::runtime_error("Canonical request exceeds quota");
        // authorized() may create/clear a world. Its caller must re-find the
        // native record afterward; never retain a vector/map iterator across it.
        auto current=[&]()->Document*{
            auto selected=functions.find(function);
            if(selected==functions.end() || selected->second->documentId!=documentToken || selected->second->context!=ctx || selected->second->request!=function)throw std::runtime_error("Extension binding changed");
            if(!authorized(*selected->second,ctx))throw std::runtime_error("Extension document access revoked");
            selected=functions.find(function);
            if(selected==functions.end() || selected->second->documentId!=documentToken || selected->second->context!=ctx || selected->second->request!=function)throw std::runtime_error("Extension binding changed during authorization");
            return selected->second;
        };
        auto doc=current();const auto role=doc->role;const auto frame=doc->frame,sourcePage=doc->page;
        FrameLease frameLease(frame);
        // Reserved view metadata is emitted only by an actual current native
        // private root. A JS method name/argument cannot claim main-frame status.
        if(method=="extension.registerView" || method=="extension.getViewsInventory" || method.rfind("downloads.",0)==0){
            if(role=="content" || !doc->mainFrame || !WKBundleFrameIsMainFrame(frameLease.value))throw std::runtime_error("Private view metadata requires a native root frame");current();
        }
        if(role=="content" && (method.rfind("tabs.",0)==0 || method.rfind("scripting.",0)==0 || method.rfind("windows.",0)==0 || method.rfind("action.",0)==0 || method.rfind("contentScripts.",0)==0 || method.rfind("alarms.",0)==0 || method.rfind("permissions.",0)==0 || method.rfind("theme.",0)==0 || method.rfind("contextMenus.",0)==0 || method.rfind("menus.",0)==0 || method=="runtime.listenLifecycle" || method=="runtime.suspendHandled" || method=="runtime.setUninstallURL" || method=="extension.isAllowedFileSchemeAccess" || method=="runtime.openOptionsPage"))throw std::runtime_error("This API requires an owned extension page");
        auto payload=endpoint(*doc);current();const auto url=frameUrl(frameLease.value);current();
        const bool userGesture=WKBundleIsProcessingUserGesture(bundle);current();
        payload.pop_back();payload+=",\"url\":"+quote(url)+",\"method\":"+quote(method)+",\"userGesture\":"+(userGesture?"true":"false")+",\"args\":"+args+"}";
        current();
        if(method=="runtime.startupClient"){
            // Client receipts are advisory metadata only. Use the existing
            // authenticated owned-page async notification path, never nested
            // synchronous host dispatch while settling an API callback.
            if(role!="popup" || !WKBundleFrameIsMainFrame(frameLease.value))throw std::runtime_error("Private popup receipt requires a native root frame");
            current();
            auto name=WKStringCreateWithUTF8CString("FluentExtensions.StartupClient"),body=WKStringCreateWithUTF8CString(payload.c_str());
            WKBundlePagePostMessage(sourcePage,name,body);WKRelease(body);WKRelease(name);
            auto text=JSStringCreateWithUTF8CString("{\"ok\":true,\"result\":null}");auto result=JSValueMakeString(ctx,text);JSStringRelease(text);return result;
        }
        auto name=WKStringCreateWithUTF8CString("FluentExtensions.Request"),body=WKStringCreateWithUTF8CString(payload.c_str());Ref reply=nullptr;
        if(role=="content"){
            // Context-wide bundle messages carry no authenticated frame/Document.
            // A missing native content channel must never fall back to that path.
            if(!WKBundleFramePostContentExtensionSynchronousMessageV1){WKRelease(body);WKRelease(name);throw std::runtime_error("Authenticated content channel is unavailable");}
            WKBundleFramePostContentExtensionSynchronousMessageV1(frameLease.value,name,body,&reply);
        }
        else{
            if(!WKBundlePagePostExtensionSynchronousMessageV2){WKRelease(body);WKRelease(name);throw std::runtime_error("Authenticated extension page channel is unavailable");}
            WKBundlePagePostExtensionSynchronousMessageV2(sourcePage,name,body,&reply);
        }
        WKRelease(body);WKRelease(name);
        std::string response="{\"ok\":false,\"error\":\"Extension host unavailable\"}";
        if(reply){response=wkText(reply);WKRelease(reply);}auto text=JSStringCreateWithUTF8CString(response.c_str());auto result=JSValueMakeString(ctx,text);JSStringRelease(text);return result;
    } catch(...) {auto text=JSStringCreateWithUTF8CString("Extension request was rejected");auto error=JSValueMakeString(ctx,text);JSStringRelease(text);if(exception)*exception=error;return nullptr;}
}
#include "ExtensionWindowViewsV1.h"
static Ref shouldInject(Ref ctx,Mutable function,Mutable,size_t count,const Ref arguments[],Ref*) {
    try {
    auto found=functions.find(function);if(found==functions.end() || count!=1 || (JSValueGetType(ctx,arguments[0])!=4 && JSValueGetType(ctx,arguments[0])!=3))return JSValueMakeBoolean(ctx,false);
    const auto documentId=found->second->documentId,id=found->second->id;
    if(!authorized(*found->second,ctx))return JSValueMakeBoolean(ctx,false);
    found=functions.find(function);if(found==functions.end() || found->second->documentId!=documentId || found->second->context!=ctx)return JSValueMakeBoolean(ctx,false);
    auto extension=extensionFor(id);auto script=extension?scriptFor(*extension,ctx,arguments[0]):nullptr;
    bool allowed=script && script->world=="ISOLATED" && matchesFrame(*script,found->second->frame,*extension);
    return JSValueMakeBoolean(ctx,allowed);
    }catch(...){return JSValueMakeBoolean(ctx,false);}
}
static Ref sourceString(const std::string& source) {
    // Package/configuration strings carry lengths. Preserve legal literal NUL
    // characters in every realm, and reject malformed UTF-8 consistently.
    if(source.size()>static_cast<size_t>(std::numeric_limits<int>::max()))return nullptr;
    auto characters=wide(source);if(!source.empty() && characters.empty())return nullptr;
    return JSStringCreateWithCharacters(reinterpret_cast<const uint16_t*>(characters.data()),characters.size());
}
static Ref evaluateValue(Ref ctx,const std::string& source) {
    auto text=sourceString(source);if(!text)return nullptr;Ref error=nullptr;auto value=JSEvaluateScript(ctx,text,nullptr,nullptr,1,&error);JSStringRelease(text);
    // Exception names/messages are package-controlled and may contain secrets.
    if(error)status("Extension resource evaluation failed (JavaScript exception)");
    return error?nullptr:value;
}
static bool evaluate(Ref ctx,const std::string& source) {return evaluateValue(ctx,source)!=nullptr;}
// Manifest CSS goes through the engine's extension style interface, which the
// website cannot see. The DOM element remains only for an engine without it.
static bool addContentStyle(Ref frame,Ref world,Ref context,const std::string& id,const std::string& css);
static void insertContentStyle(Ref frame,Ref world,Ref ctx,const std::string& id,const std::string& css) {
    if(css.empty() || addContentStyle(frame,world,ctx,id,css))return;
    status("Extension content CSS used the page style fallback");
    evaluate(ctx,"(()=>{const style=document.createElement('style');style.textContent="+quote(css)+";const mount=()=>{const root=document.head||document.documentElement;if(!root)return false;root.appendChild(style);return true;};if(!mount()){const observer=new MutationObserver(()=>{if(mount())observer.disconnect();});observer.observe(document,{childList:true,subtree:true});}})()");
}
static bool evaluateMainSource(Ref ctx,const std::string& source) {
    // The configuration string is length-bearing. A package source may contain
    // U+0000 in a legal string literal; UTF8CString would silently truncate it.
    // Conversion is strict and uses an explicit UTF-16 length, with no synthetic
    // source URL or wrapper that could leak package/native identities to MAIN.
    auto text=sourceString(source);if(!text)return false;Ref error=nullptr;
    JSEvaluateScript(ctx,text,nullptr,nullptr,1,&error);JSStringRelease(text);
    if(error)status("Extension MAIN resource evaluation failed (JavaScript exception)");return !error;
}
// Every operation below is selected by a private native binding and installed
// stable key. Nothing installed in MAIN can call back into this runner. Native
// context getters can clear worlds/reenter lifecycle callbacks, so copy identity
// before querying and re-find the binding after every potentially clearing call.
static bool currentMainScript(Mutable function,const std::string& bindingId,Ref ctx,const std::string& key,const Script* expected,Script* selected=nullptr) {
    auto found=mainScriptRunners.find(function);if(found==mainScriptRunners.end() || found->second->bindingId!=bindingId || found->second->context!=ctx)return false;
    const auto page=found->second->page,frame=found->second->frame,world=found->second->world;const auto normal=found->second->normalContext;
    const auto id=found->second->id,revision=found->second->revision,navigation=found->second->navigationId,identity=found->second->nativeIdentity;
    auto live=[&](){
        auto binding=mainScriptRunners.find(function);auto state=frameStates.find(frame);auto mapped=framePages.find(frame);auto extension=extensionFor(id);
        return binding!=mainScriptRunners.end() && binding->second->bindingId==bindingId && binding->second->context==ctx && pages.count(page) && userTabs.count(page) && !registrations.count(page)
            && mapped!=framePages.end() && mapped->second==page && state!=frameStates.end() && state->second.page==page && state->second.navigationId==navigation && state->second.normalContext==normal
            && extension && extension->world==world && extension->mainRevision==revision && nativeIdentityCurrent(page,frame,identity);
    };
    if(WKBundleFrameForJavaScriptContext(ctx)!=frame)return false;
    FrameLease frameLease(frame);
    if(!live())return false;
    if(WKBundleFrameGetJavaScriptContextForWorld(frame,world)!=ctx || !live())return false;
    if(WKBundleFrameGetJavaScriptContextForWorld(frame,WKBundleScriptWorldNormalWorld())!=normal || !live())return false;
    auto extension=extensionFor(id);auto script=std::find_if(extension->scripts.begin(),extension->scripts.end(),[&](const Script& candidate){return candidate.key==key && candidate.world=="MAIN" && candidate.registrationId.empty();});
    if(script==extension->scripts.end())return false;auto copy=*script;
    if((expected && copy!=*expected) || !matchesFrame(copy,frame,*extension) || !live())return false;
    if(selected)*selected=std::move(copy);return true;
}
static Ref runMainScript(Ref ctx,Mutable function,Mutable,size_t count,const Ref arguments[],Ref*) {
    try {
        auto found=mainScriptRunners.find(function);if(found==mainScriptRunners.end() || count!=1 || JSValueGetType(ctx,arguments[0])!=4)return JSValueMakeBoolean(ctx,false);
        const auto bindingId=found->second->bindingId,key=valueText(ctx,arguments[0]);Script script;
        if(key.size()>128 || !currentMainScript(function,bindingId,ctx,key,nullptr,&script))return JSValueMakeBoolean(ctx,false);
        found=mainScriptRunners.find(function);if(found==mainScriptRunners.end())return JSValueMakeBoolean(ctx,false);
        if(found->second->executedScripts.contains(key))return JSValueMakeBoolean(ctx,true);
        found->second->executedScripts.insert(key);const auto normal=found->second->normalContext;const auto frame=found->second->frame,world=found->second->world;const auto id=found->second->id;
        ContextLease isolatedLease(ctx),normalLease(normal);
        bool success=true;
        // CSS never acquires a package resource principal merely because the
        // JS world is MAIN.
        for(auto& css:script.css){if(!currentMainScript(function,bindingId,ctx,key,&script))return JSValueMakeBoolean(ctx,false);insertContentStyle(frame,world,ctx,id,css);}
        for(auto& source:script.js){
            if(!currentMainScript(function,bindingId,ctx,key,&script))return JSValueMakeBoolean(ctx,false);
            // Direct native evaluation preserves top-level bindings. No eval,
            // DOM script tag, IIFE, source URL or extension token enters MAIN.
            success=evaluateMainSource(normal,source) && success;
        }
        if(!currentMainScript(function,bindingId,ctx,key,&script))return JSValueMakeBoolean(ctx,false);
        status(success ? "Extension MAIN content block succeeded" : "Extension MAIN content block failed");return JSValueMakeBoolean(ctx,success);
    }catch(...){return JSValueMakeBoolean(ctx,false);}
}
static void installMainScriptRunner(Ref page,Ref frame,Ref world,const std::string& id) {
    if(!pages.count(page) || !userTabs.count(page) || registrations.count(page))return;
    FrameLease frameLease(frame);auto context=WKBundleFrameGetJavaScriptContextForWorld(frame,world);if(!context)return;
    ContextLease contextLease(context);auto& state=trackFrame(page,frame);auto navigation=state.navigationId;auto normal=state.normalContext;
    auto extension=extensionFor(id);if(!extension || extension->world!=world)return;
    for(auto& pair:mainScriptRunners)if(pair.second->page==page && pair.second->frame==frame && pair.second->world==world && pair.second->context==context && pair.second->navigationId==navigation)return;
    if(mainScriptRunners.size()>=2048 || std::count_if(mainScriptRunners.begin(),mainScriptRunners.end(),[&](const auto& pair){return pair.second->page==page;})>=1024)throw std::runtime_error("MAIN script binding limit exceeded");
    auto binding=std::make_unique<MainScriptRunner>();binding->id=id;binding->bindingId=token('b');binding->revision=extension->mainRevision;binding->navigationId=navigation;
    binding->nativeIdentity=nativeIdentity(page,frame);binding->page=page;binding->frame=frame;binding->world=world;binding->context=JSGlobalContextRetain(context);binding->normalContext=normal;
    auto name=JSStringCreateWithUTF8CString("__fluentExtensionRunMainScript");auto function=JSObjectMakeFunctionWithCallback(context,name,runMainScript);Ref error=nullptr;
    if(!function){JSStringRelease(name);throw std::runtime_error("Could not create private MAIN trigger");}
    JSValueProtect(context,function);binding->function=function;
    // ReadOnly|DontEnum|DontDelete in the pinned JSC header. This private
    // isolated-world function has no source/code parameter and is also rooted
    // while native state references its object pointer.
    JSObjectSetProperty(context,JSContextGetGlobalObject(context),name,function,2|4|8,&error);JSStringRelease(name);
    if(error)throw std::runtime_error("Could not install private MAIN trigger");
    // The property write can run script. Do not bind a frame that has changed.
    auto current=frameStates.find(frame);auto owner=extensionFor(id);
    if(!pages.count(page) || WKBundleFrameGetPage(frame)!=page || current==frameStates.end() || current->second.navigationId!=navigation || !owner || owner->world!=world)throw std::runtime_error("Document changed during MAIN trigger installation");
    mainScriptRunners.emplace(function,std::move(binding));
}
static Ref runScript(Ref ctx,Mutable function,Mutable,size_t count,const Ref arguments[],Ref*) {
    try {
        auto found=functions.find(function);if(found==functions.end() || count!=1 || (JSValueGetType(ctx,arguments[0])!=4 && JSValueGetType(ctx,arguments[0])!=3)){status("Extension script runner has no live native binding");return JSValueMakeBoolean(ctx,false);}
        auto documentId=found->second->documentId;
        if(!authorized(*found->second,ctx)){status("Extension script runner authorization rejected");return JSValueMakeBoolean(ctx,false);}
        // Context lookup can clear a world. Re-find the binding before touching
        // its document again, and copy sources before extension JS can reenter.
        found=functions.find(function);if(found==functions.end() || found->second->documentId!=documentId || found->second->context!=ctx)return JSValueMakeBoolean(ctx,false);
        auto& doc=*found->second;auto extension=extensionFor(doc.id);auto selected=extension?scriptFor(*extension,ctx,arguments[0]):nullptr;
        if(!selected || selected->world!="ISOLATED" || !matchesFrame(*selected,doc.frame,*extension)){status("Extension content block no longer matches or is unregistered");return JSValueMakeBoolean(ctx,false);}
        auto script=*selected;
        if(doc.executedScripts.contains(script.key))return JSValueMakeBoolean(ctx,true);
        if(!script.registrationId.empty()){
            if(doc.registrationId.empty()){
                const auto navigation=trackFrame(doc.page,doc.frame).navigationId;
                found=functions.find(function);if(found==functions.end() || found->second->documentId!=documentId || found->second->context!=ctx)return JSValueMakeBoolean(ctx,false);
                found->second->registrationId=script.registrationId;found->second->registrationAboutBlank=script.matchAboutBlank;found->second->navigationId=navigation;
            }
            // A process can still have an older configuration in its queue.
            // The UI owner must accept this exact active registration before
            // code runs. This also binds upgrades of an existing script world.
            CreationParser reply(privateHostCall(ctx,found->second->request,"runtime.registrationReady","{\"registrationId\":"+quote(script.registrationId)+"}"));
            auto ok=property(reply.context,reply.root,"ok");if(JSValueGetType(reply.context,ok)!=2 || !JSValueToBoolean(reply.context,ok))return JSValueMakeBoolean(ctx,false);
        }
        auto currentBinding=[&](){
            auto current=functions.find(function);if(current==functions.end() || current->second->documentId!=documentId || current->second->context!=ctx)return false;
            if(!authorized(*current->second,ctx))return false;
            current=functions.find(function);return current!=functions.end() && current->second->documentId==documentId && current->second->context==ctx;
        };
        if(!currentBinding())return JSValueMakeBoolean(ctx,false);
        found=functions.find(function);if(found==functions.end())return JSValueMakeBoolean(ctx,false);
        found->second->executedScripts.insert(script.key);
        auto page=found->second->page,frame=found->second->frame,world=found->second->world;auto id=found->second->id,navigation=found->second->navigationId;
        ContextLease lease(ctx);
        // Evaluate the original installed resource directly in its isolated
        // context. A JS eval/string wrapper would change top-level semantics
        // and could inherit the website's unsafe-eval restriction.
        for(auto& css:script.css){if(!currentBinding())return JSValueMakeBoolean(ctx,false);insertContentStyle(frame,world,ctx,id,css);}
        bool success=true;for(auto& source:script.js){if(!currentBinding())return JSValueMakeBoolean(ctx,false);success=evaluate(ctx,source) && success;}
        if(!currentBinding())return JSValueMakeBoolean(ctx,false);
        // A document-start listener is usable after its synchronous initializer,
        // even while the HTML response is still loading. Exceptions preserve
        // earlier listener effects, just like programmatic injection does.
        if(!script.registrationId.empty())signalScriptReady(page,frame,id,navigation,documentId,ctx);
        status(success ? "Extension content block succeeded" : "Extension content block failed");
        return JSValueMakeBoolean(ctx,success);
    }catch(...){return JSValueMakeBoolean(ctx,false);}
}

static Ref runRegisteredScripts(Ref ctx,Mutable function,Mutable,size_t count,const Ref arguments[],Ref*){
    try{
        auto found=functions.find(function);if(found==functions.end() || count!=1 || JSValueGetType(ctx,arguments[0])!=4)return JSValueMakeBoolean(ctx,false);
        const auto documentId=found->second->documentId,id=found->second->id;const auto frame=found->second->frame;const auto phase=valueText(ctx,arguments[0]);
        if(phase!="document_start" && phase!="document_end" && phase!="document_idle")return JSValueMakeBoolean(ctx,false);
        if(!authorized(*found->second,ctx))return JSValueMakeBoolean(ctx,false);
        auto extension=extensionFor(id);if(!extension || !extension->registeredScripts)return JSValueMakeBoolean(ctx,false);
        std::vector<std::string> keys;for(const auto& script:extension->scripts)if(!script.registrationId.empty() && script.runAt==phase && matchesFrame(script,frame,*extension))keys.push_back(script.key);
        for(const auto& key:keys){
            found=functions.find(function);if(found==functions.end() || found->second->documentId!=documentId || found->second->context!=ctx)return JSValueMakeBoolean(ctx,false);
            const auto runner=found->second->run;auto text=JSStringCreateWithUTF8CString(key.c_str());Ref selected[]={JSValueMakeString(ctx,text)};JSStringRelease(text);runScript(ctx,runner,nullptr,1,selected,nullptr);
        }
        return JSValueMakeBoolean(ctx,true);
    }catch(...){return JSValueMakeBoolean(ctx,false);}
}
// Installed only in a natively registered, excluded background Document. It
// bypasses neither page CSP nor WebKit's native same-package fetch path.
static const char backgroundFetchBootstrap[]=R"JS(// Complete replacement body for ExtensionAdapter.cpp's
// Private background fetch broker implementation.
// This is a private bootstrap, installed only in an excluded native background
// Document. Same-package requests keep WebKit's original fetch/CSP path.
(()=>{
    if(globalThis.__fluentExtensionRole!=='background')return;
    const native=globalThis.__fluentExtensionRequest;
    const originalFetch=globalThis.fetch.bind(globalThis),NativeResponse=Response,NativeHeaders=Headers;
    const NativeBlob=Blob,NativeURLSearchParams=URLSearchParams,NativeTextEncoder=TextEncoder;
    const encode=globalThis.btoa.bind(globalThis),decode=globalThis.atob.bind(globalThis),requests=new Map();
    const maximumRequestBytes=524288;
    const forbiddenHeaders=new Set(['accept-charset','accept-encoding','access-control-request-headers','access-control-request-method','connection','content-length','cookie','cookie2','date','dnt','expect','host','keep-alive','origin','permissions-policy','proxy-authorization','referer','set-cookie','set-cookie2','te','trailer','transfer-encoding','upgrade','user-agent','via']);
    const call=(method,args)=>{const reply=JSON.parse(native(method,JSON.stringify(args)));if(!reply.ok)throw new TypeError(reply.error);return reply.result;};
    const abortError=()=>new DOMException('The background fetch was aborted.','AbortError');
    const settle=(id,error,value)=>{const pending=requests.get(id);if(!pending)return;requests.delete(id);clearTimeout(pending.timer);pending.signal?.removeEventListener('abort',pending.abort);if(error)pending.reject(error);else pending.resolve(value);};
    Object.defineProperty(globalThis,'__fluentBackgroundFetchDeliver',{value:message=>{
        if(message.type!=='background.fetch.result' || !requests.has(message.requestId))return;
        if(message.error){settle(message.requestId,message.error==='AbortError'?abortError():new TypeError(message.error));return;}
        try{
            const value=message.response;
            if(!value || !Number.isInteger(value.Status) || value.Status<200 || value.Status>599 || typeof value.BodyBase64!=='string' || value.BodyBase64.length>1398104)throw new TypeError('Invalid background response');
            const binary=decode(value.BodyBase64),bytes=new Uint8Array(binary.length);for(let index=0;index<binary.length;index++)bytes[index]=binary.charCodeAt(index);
            const response=new NativeResponse(value.Bodyless===true || [204,205,304].includes(value.Status)?null:bytes,{status:value.Status,statusText:value.StatusText,headers:new NativeHeaders(value.Headers)});
            const decorate=item=>{Object.defineProperties(item,{url:{value:value.Url},redirected:{value:value.Redirected},type:{value:'basic'}});const clone=item.clone.bind(item);Object.defineProperty(item,'clone',{value:()=>decorate(clone())});return item;};
            settle(message.requestId,null,decorate(response));
        }catch{settle(message.requestId,new TypeError('Invalid background response'));}
    },writable:false,configurable:false});
    Object.defineProperty(globalThis,'fetch',{value:(input,options)=>Promise.resolve().then(async()=>{
        if(typeof input!=='string' && !(input instanceof URL))throw new TypeError('Background broker supports URL strings, not Request objects.');
        const url=new URL(input,location.href);
        if(url.origin===location.origin)return originalFetch(input,options);
        // The per-page native scheme handler checks package/frame authority;
        // this is a local asset read, not a brokered HTTP request.
        if(url.protocol==='fluent-extension-resource:')return originalFetch(input,options);
        if(!['http:','https:'].includes(url.protocol) || url.username || url.password)throw new TypeError('Only credential-free HTTP(S) URLs are supported.');
        if(options!==undefined && (options===null || typeof options!=='object' || Array.isArray(options)))throw new TypeError('Invalid background fetch options');
        const init=options??{};
        const supported=new Set(['method','headers','body','cache','credentials','referrer','redirect','signal']);
        if(Reflect.ownKeys(init).some(key=>typeof key!=='string' || !supported.has(key)))throw new TypeError('This background fetch option is not supported.');
        if(init.method!==undefined && typeof init.method!=='string')throw new TypeError('Invalid background HTTP method');
        const method=(init.method??'GET').toUpperCase();
        if(!['GET','HEAD','POST','PUT','PATCH','DELETE','OPTIONS'].includes(method))throw new TypeError('Unsupported background HTTP method');
        if(init.cache!==undefined && !['default','force-cache','no-cache','no-store','reload'].includes(init.cache))throw new TypeError('Unsupported fetch cache mode.');
        // This host never takes cookies, cached HTTP credentials, client
        // certificates or a referring website URL from the browser profile.
        if(init.credentials!==undefined && init.credentials!=='omit')throw new TypeError('Background broker is cookie-less.');
        if(init.redirect!==undefined && !['follow','error'].includes(init.redirect))throw new TypeError('Unsupported redirect mode.');
        if(init.referrer!==undefined && typeof init.referrer!=='string')throw new TypeError('Invalid referrer.');
        if(init.referrer && (init.referrer.length>8192 || !['http:','https:'].includes(new URL(init.referrer).protocol)))throw new TypeError('Unsupported referrer.');
        const signal=init.signal;
        if(signal!==undefined && signal!==null && !(signal instanceof AbortSignal))throw new TypeError('Invalid abort signal.');
        if(signal?.aborted)throw abortError();
        const headers=new NativeHeaders(init.headers);
        let bodyBase64=null;
        if(init.body!==undefined && init.body!==null){
            if(method==='GET' || method==='HEAD')throw new TypeError('GET/HEAD cannot have a body');
            let bytes,contentType='';const body=init.body;
            if(typeof body==='string' || body instanceof NativeURLSearchParams){
                const text=typeof body==='string'?body:body.toString();if(text.length>maximumRequestBytes)throw new TypeError('Background request body exceeds 512 KiB');
                bytes=new NativeTextEncoder().encode(text);contentType=typeof body==='string'?'text/plain;charset=UTF-8':'application/x-www-form-urlencoded;charset=UTF-8';
            }
            else if(body instanceof NativeBlob){
                if(body.size>maximumRequestBytes)throw new TypeError('Background request body exceeds 512 KiB');bytes=new Uint8Array(await body.arrayBuffer());contentType=body.type;
            }
            else if(body instanceof ArrayBuffer){if(body.byteLength>maximumRequestBytes)throw new TypeError('Background request body exceeds 512 KiB');bytes=new Uint8Array(body);}
            else if(ArrayBuffer.isView(body)){if(body.byteLength>maximumRequestBytes)throw new TypeError('Background request body exceeds 512 KiB');bytes=new Uint8Array(body.buffer,body.byteOffset,body.byteLength);}
            else throw new TypeError('Background body supports text, URLSearchParams, Blob or a byte buffer');
            if(bytes.byteLength>maximumRequestBytes)throw new TypeError('Background request body exceeds 512 KiB');
            if(!headers.has('content-type') && contentType)headers.set('content-type',contentType);
            let binary='';for(let start=0;start<bytes.length;start+=16384)binary+=String.fromCharCode(...bytes.subarray(start,start+16384));bodyBase64=encode(binary);
        }
        const headerPairs=[...headers.entries()];let headerBytes=0;
        if(headerPairs.length>64)throw new TypeError('Too many background request headers');
        for(const [name,value] of headerPairs){
            if(name.length>256 || forbiddenHeaders.has(name) || name.startsWith('sec-') || name.startsWith('proxy-') || value.length>8192 || /[^\x20-\x7e]/.test(value))throw new TypeError('Forbidden or unsupported background request header');
            headerBytes+=name.length+value.length+4;if(headerBytes>16384)throw new TypeError('Background request headers exceed 16 KiB');
        }
        if(signal?.aborted)throw abortError();
        // The host repeats validation and actual native-document/host-grant
        // probes at every redirect; a JS header list grants no authority.
        url.hash='';const ack=call('backgroundFetch.start',{url:url.href,method,headers:headerPairs,bodyBase64,redirect:init.redirect??'follow',cache:init.cache??'default'});
        if(!ack || typeof ack.pendingId!=='string')throw new TypeError('Background broker did not accept the request.');
        return new Promise((resolve,reject)=>{
            const abort=()=>{try{call('backgroundFetch.abort',{requestId:ack.pendingId});}catch{}settle(ack.pendingId,abortError());};
            const timer=setTimeout(()=>{try{call('backgroundFetch.abort',{requestId:ack.pendingId});}catch{}settle(ack.pendingId,new TypeError('Background fetch timed out.'));},25000);
            requests.set(ack.pendingId,{resolve,reject,timer,signal,abort});signal?.addEventListener('abort',abort,{once:true});if(signal?.aborted)abort();
        });
    }),writable:false,configurable:false});
})()
)JS";


static const char backgroundXhrBootstrap[]=R"JS((()=>{
    // Installed only into a native authenticated background document. Local
    // package requests retain real WebKit XHR; anonymous cross-origin HTTP(S)
    // uses the same native-document/host-grant broker as background fetch.
    const NativeXHR=globalThis.XMLHttpRequest,native=globalThis.__fluentExtensionRequest;
    const states=new WeakMap(),requests=new Map(),maximum=32*1024*1024;
    const call=(method,args)=>{const reply=JSON.parse(native(method,JSON.stringify(args)));if(!reply.ok)throw new DOMException(reply.error,'NetworkError');return reply.result;};
    const sameOrigin=url=>url.protocol===location.protocol && url.hostname===location.hostname && url.port===location.port;
    const state=xhr=>states.get(xhr);
    const emit=(xhr,type,loaded=0)=>xhr.dispatchEvent(new ProgressEvent(type,{lengthComputable:false,loaded,total:0}));
    const change=(xhr,value)=>{state(xhr).readyState=value;xhr.dispatchEvent(new Event('readystatechange'));};
    const detach=s=>{clearTimeout(s.timer);s.timer=undefined;if(s.requestId)requests.delete(s.requestId);};
    const cancel=s=>{const requestId=s.requestId;s.sending=false;detach(s);s.requestId=undefined;if(requestId){try{call('backgroundXhr.abort',{requestId});}catch{}}};
    const reset=s=>Object.assign(s,{status:0,statusText:'',responseURL:'',headers:[],loaded:0,text:'',parts:[],response:null,decoder:undefined});
    const current=(s,generation,requestId)=>s.remote && s.sending && s.generation===generation && (requestId===undefined || s.requestId===requestId);
    const stop=(xhr,type,notify=true)=>{
        const s=state(xhr);if(!s?.remote)return;
        const active=s.sending,generation=s.generation;cancel(s);
        if(active){reset(s);change(xhr,4);if(notify && s.generation===generation){emit(xhr,type);if(s.generation===generation)emit(xhr,'loadend');}}
        if(type==='abort' && s.generation===generation && s.readyState===4){reset(s);s.readyState=0;}
    };
    const arm=xhr=>{const s=state(xhr),generation=s.generation;clearTimeout(s.timer);if(s.sending && s.timeout>0)s.timer=setTimeout(()=>{if(current(s,generation))stop(xhr,'timeout');},Math.max(0,s.timeout-(performance.now()-s.started)));};
    const decoder=s=>{
        if(s.decoder || !['','text','json'].includes(s.responseType))return;
        // HEADERS_RECEIVED handlers may still change type/MIME. Select only
        // when bytes arrive; an unknown charset falls back to UTF-8. JSON's
        // response conversion always uses UTF-8, independent of MIME charset.
        const charset=mime=>/charset\s*=\s*["']?([^;\s"']+)/i.exec(mime)?.[1];
        const header=s.headers.find(pair=>pair[0].toLowerCase()==='content-type')?.[1] || '';
        const label=s.responseType==='json'?'utf-8':charset(s.mime)||charset(header)||'utf-8';
        try{s.decoder=new TextDecoder(label);}catch{s.decoder=new TextDecoder('utf-8');}
    };
    const encodeBody=async body=>{
        if(body==null)return null;
        let bytes;
        if(typeof body==='string' || body instanceof URLSearchParams)bytes=new TextEncoder().encode(String(body));
        else if(body instanceof Blob){if(body.size>524288)throw new DOMException('XHR request body exceeds 512 KiB.','QuotaExceededError');bytes=new Uint8Array(await body.arrayBuffer());}
        else if(body instanceof ArrayBuffer)bytes=new Uint8Array(body);
        else if(ArrayBuffer.isView(body))bytes=new Uint8Array(body.buffer,body.byteOffset,body.byteLength);
        else throw new DOMException('This XHR body type is not supported.','NotSupportedError');
        if(bytes.byteLength>524288)throw new DOMException('XHR request body exceeds 512 KiB.','QuotaExceededError');
        let binary='';for(let offset=0;offset<bytes.length;offset+=8192)binary+=String.fromCharCode(...bytes.subarray(offset,offset+8192));return btoa(binary);
    };
    class ExtensionXMLHttpRequest extends NativeXHR {
        constructor(){
            super();states.set(this,{remote:false,generation:0,timeout:0,mime:'',suppressNative:false});
            // A native request can be reopened into the broker on this same
            // instance. Retiring it must not leak its abort/late native events
            // into the new synthetic request or reenter open() halfway through.
            const guard=event=>{const s=state(this);if(event.isTrusted && (s.suppressNative || s.remote))event.stopImmediatePropagation();};
            for(const type of ['readystatechange','loadstart','progress','abort','error','timeout','load','loadend']){this.addEventListener(type,guard,true);this.upload.addEventListener(type,guard,true);}
        }
        open(method,url,async=true,user,password){
            const s=state(this),target=new URL(String(url),location.href),remote=!sameOrigin(target) && ['http:','https:'].includes(target.protocol);
            if(!remote){
                if(!s.remote){s.generation++;return super.open(method,url,async,user,password);}
                const previous=s.readyState;
                if(!async && (s.timeout!==0 || s.responseType!==''))throw new DOMException('Synchronous XHR cannot retain timeout/type settings.','InvalidAccessError');
                s.suppressNative=true;
                try{super.open(method,url,async,user,password);super.responseType=s.responseType;if(s.mime)super.overrideMimeType(s.mime);}
                finally{s.suppressNative=false;}
                cancel(s);s.generation++;s.remote=false;
                if(previous!==1)this.dispatchEvent(new Event('readystatechange'));return;
            }
            if(!async)throw new DOMException('Synchronous cross-origin extension XHR is unsupported.','InvalidAccessError');
            if(target.username || target.password || user!=null && String(user)!=='' || password!=null && String(password)!=='')throw new DOMException('Credential-bearing extension XHR is unsupported.','InvalidAccessError');
            const requestMethod=String(method).toUpperCase(),responseType=s.remote?s.responseType:super.responseType,previous=this.readyState;
            if(!['GET','HEAD','POST','PUT','PATCH','DELETE','OPTIONS'].includes(requestMethod))throw new DOMException('Unsupported extension HTTP method.','SecurityError');
            if(!['','text','arraybuffer','blob','json'].includes(responseType))throw new DOMException('Unsupported extension XHR responseType.','NotSupportedError');
            // Validate first; a rejected open leaves its existing request live.
            // Reopen cancellation itself is quiet, matching XHR open semantics.
            s.generation++;
            if(s.remote)cancel(s);
            else {s.timeout=super.timeout;s.suppressNative=true;try{super.abort();}finally{s.suppressNative=false;}}
            target.hash='';reset(s);
            Object.assign(s,{remote:true,url:target.href,method:requestMethod,readyState:1,requestHeaders:[],sending:false,responseType,requestId:undefined});
            if(previous!==1)change(this,1);
        }
        send(body=null){
            const s=state(this);if(!s.remote)return super.send(body);
            if(s.readyState!==1 || s.sending)throw new DOMException('XHR is not open.','InvalidStateError');
            if(super.withCredentials)throw new DOMException('Cross-origin extension XHR is anonymous.','NotSupportedError');
            if(body!=null && !(typeof body==='string' || body instanceof URLSearchParams || body instanceof Blob || body instanceof ArrayBuffer || ArrayBuffer.isView(body)))throw new DOMException('Unsupported XHR body.','NotSupportedError');
            s.sending=true;s.started=performance.now();const generation=s.generation;emit(this,'loadstart');
            if(!current(s,generation))return;arm(this);
            encodeBody(s.method==='GET' || s.method==='HEAD'?null:body).then(bodyBase64=>{
                if(!current(s,generation))return;
                const ack=call('backgroundXhr.start',{url:s.url,method:s.method,headers:s.requestHeaders,bodyBase64});
                if(!ack || typeof ack.requestId!=='string' || ack.requestId.length===0 || ack.requestId.length>256)throw new Error('Invalid XHR request acknowledgement');
                if(!current(s,generation)){try{call('backgroundXhr.abort',{requestId:ack.requestId});}catch{}return;}
                s.requestId=ack.requestId;requests.set(s.requestId,this);
            }).catch(()=>{if(current(s,generation))stop(this,'error');});
        }
        abort(){if(state(this).remote)stop(this,'abort');else super.abort();}
        setRequestHeader(name,value){const s=state(this);if(!s.remote)return super.setRequestHeader(name,value);if(s.readyState!==1 || s.sending)throw new DOMException('XHR headers are already sent.','InvalidStateError');name=String(name).toLowerCase();value=String(value);const existing=s.requestHeaders.find(pair=>pair[0]===name);if(existing)existing[1]+=', '+value;else s.requestHeaders.push([name,value]);}
        getResponseHeader(name){const s=state(this);if(!s.remote)return super.getResponseHeader(name);if(s.readyState<2)return null;const values=s.headers.filter(pair=>pair[0].toLowerCase()===String(name).toLowerCase()).map(pair=>pair[1]);return values.length?values.join(', '):null;}
        getAllResponseHeaders(){const s=state(this);if(!s.remote)return super.getAllResponseHeaders();return s.readyState<2?'':s.headers.map(pair=>pair[0].toLowerCase()+': '+pair[1]+'\r\n').join('');}
        overrideMimeType(mime){const s=state(this);mime=String(mime).slice(0,1024);if(!s.remote){super.overrideMimeType(mime);s.mime=mime;return;}if(s.readyState>=3)throw new DOMException('XHR response is loading.','InvalidStateError');s.mime=mime;}
        get readyState(){return state(this)?.remote?state(this).readyState:super.readyState;}
        get status(){return state(this)?.remote?state(this).status:super.status;}
        get statusText(){return state(this)?.remote?state(this).statusText:super.statusText;}
        get responseURL(){return state(this)?.remote?state(this).responseURL:super.responseURL;}
        get responseText(){const s=state(this);if(!s?.remote)return super.responseText;if(s.responseType!=='' && s.responseType!=='text')throw new DOMException('XHR responseType is not text.','InvalidStateError');return s.readyState>=3?s.text:'';}
        get response(){const s=state(this);if(!s?.remote)return super.response;if(s.responseType==='' || s.responseType==='text')return s.readyState>=3?s.text:'';return s.readyState===4?s.response:null;}
        get responseXML(){if(!state(this)?.remote)return super.responseXML;return null;}
        get responseType(){return state(this)?.remote?state(this).responseType:super.responseType;}
        set responseType(value){const s=state(this);if(!s?.remote){super.responseType=value;return;}value=String(value);if(!['','text','arraybuffer','blob','json'].includes(value))throw new DOMException('Unsupported extension XHR responseType.','NotSupportedError');if(s.readyState>=3)throw new DOMException('XHR response is loading.','InvalidStateError');s.responseType=value;}
        get timeout(){return state(this)?.remote?state(this).timeout:super.timeout;}
        set timeout(value){value=Number(value);if(!Number.isFinite(value) || value<0 || value>2147483647)throw new TypeError('Invalid XHR timeout');super.timeout=value;const s=state(this);if(s){s.timeout=Math.trunc(value);if(s.remote)arm(this);}}
    }
    Object.defineProperty(globalThis,'__fluentBackgroundXhrDeliver',{value:message=>{
        const xhr=requests.get(message.requestId);if(!xhr)return;const s=state(xhr),generation=s.generation;
        if(!current(s,generation,message.requestId))return;
        try{if(message.type==='background.xhr.complete'){
            if(message.error){stop(xhr,message.error==='AbortError'?'abort':'error');return;}
            decoder(s);
            if(s.decoder)s.text+=s.decoder.decode();
            if(s.responseType==='json'){try{s.response=JSON.parse(s.text);}catch{s.response=null;}}
            else if(s.responseType==='blob')s.response=new Blob(s.parts,{type:s.mime || xhr.getResponseHeader('content-type') || ''});
            else if(s.responseType==='arraybuffer'){const all=new Uint8Array(s.loaded);let at=0;for(const part of s.parts){all.set(part,at);at+=part.length;}s.response=all.buffer;}
            s.parts=[];s.decoder=undefined;s.sending=false;detach(s);s.requestId=undefined;change(xhr,4);
            if(s.generation===generation){emit(xhr,'load',s.loaded);if(s.generation===generation)emit(xhr,'loadend',s.loaded);}return;
        }
            if(message.type==='background.xhr.headers'){
                const h=message.data;s.status=h.Status;s.statusText=h.StatusText;s.responseURL=h.Url;s.headers=h.Headers;
                change(xhr,2);
            }else if(message.type==='background.xhr.data'){
                if(s.readyState!==2 && s.readyState!==3)throw new Error('XHR data preceded response headers');
                if(typeof message.data.bodyBase64!=='string' || message.data.bodyBase64.length>87384)throw new Error('XHR response chunk limit');
                const binary=atob(message.data.bodyBase64);if(binary.length>65536 || s.loaded+binary.length>maximum)throw new Error('XHR response limit');
                const bytes=new Uint8Array(binary.length);for(let i=0;i<binary.length;i++)bytes[i]=binary.charCodeAt(i);s.loaded+=bytes.length;
                decoder(s);
                if(s.decoder)s.text+=s.decoder.decode(bytes,{stream:true});else s.parts.push(bytes);
                if(s.readyState!==3)change(xhr,3);
                if(s.generation===generation && s.sending)emit(xhr,'progress',s.loaded);
            }
        }catch{if(current(s,generation,message.requestId))stop(xhr,'error');}
        finally{if(current(s,generation,message.requestId)){try{call('backgroundXhr.ack',{requestId:message.requestId,sequence:message.sequence});}catch{stop(xhr,'error');}}}
    },writable:false,configurable:false});
    Object.defineProperty(globalThis,'XMLHttpRequest',{value:ExtensionXMLHttpRequest,writable:true,configurable:true});
})();
)JS";

static const char bootstrap[]=R"JS((()=>{
    const native=globalThis.__fluentExtensionRequest;
    // Capture only browser-owned catalog data. Keep it out of the public API;
    // callers receive strings/copies, never a mutable reference to the cache.
    const locale=globalThis.__fluentExtensionLocale??{};
    delete globalThis.__fluentExtensionLocale;
    const privileged=['background','popup','options'].includes(globalThis.__fluentExtensionRole);
    const call=(method,args)=>{const reply=JSON.parse(native(method,JSON.stringify(args)));if(!reply.ok)throw new Error(reply.error);return reply.result;};
    // Firefox's PSL API is synchronous. Returning a Promise here silently
    // breaks current uBO's domain classification and disables its fallback.
    // Availability and each lookup are reauthorized by the native host.
    const suffixHostname=hostname=>{if(typeof hostname!=='string')throw new TypeError('The hostname must be a string');return hostname;};
    const publicSuffix=Object.freeze({
        getDomain:(hostname,options={})=>call('publicSuffix.getDomain',{hostname:suffixHostname(hostname),options}),
        getKnownSuffix:hostname=>call('publicSuffix.getKnownSuffix',{hostname:suffixHostname(hostname)}),
        isKnownSuffix:hostname=>call('publicSuffix.isKnownSuffix',{hostname:suffixHostname(hostname)})
    });
    let lastError;
    const asyncCall=(method,args,callback)=>{const promise=Promise.resolve().then(()=>call(method,args));if(typeof callback==='function'){promise.then(value=>callback(value),error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}return promise;};
    let ownedErrorReports=0;
    // Observe only a finite name category. Never coerce a reason or read its
    // message/stack; hostile name/event getters cannot escape this diagnostic.
    const ownedErrorNameCategory=reason=>{
        try{
            if(reason===null || (typeof reason!=='object' && typeof reason!=='function'))return 'other';
            switch(reason.name){
                case "Error":return "error";
                case "EvalError":return "eval-error";
                case "RangeError":return "range-error";
                case "ReferenceError":return "reference-error";
                case "SyntaxError":return "syntax-error";
                case "TypeError":return "type-error";
                case "URIError":return "uri-error";
                case "AggregateError":return "aggregate-error";
                case "CompileError":return "compile-error";
                case "LinkError":return "link-error";
                case "RuntimeError":return "wasm-runtime-error";
                case "SecurityError":return "security";
                case "VersionError":return "version";
                case "QuotaExceededError":return "quota";
                case "DataError":return "data";
                case "ConstraintError":return "constraint";
                case "TransactionInactiveError":return "transaction-inactive";
                case "InvalidStateError":return "invalid-state";
                case "NotSupportedError":return "not-supported";
                case "AbortError":return "abort";
                case "NotAllowedError":return "not-allowed";
                case "NotFoundError":return "not-found";
                case "OperationError":return "operation";
                case "DataCloneError":return "data-clone";
                case "NetworkError":return "network";
                case "TimeoutError":return "timeout";
                case "UnknownError":return "unknown";
                case "ReadOnlyError":return "read-only";
                case "InvalidAccessError":return "invalid-access";
            }
        }catch{}
        return 'other';
    };
    // Numeric locations are untrusted observations, not source identity. Read
    // no filename/sourceURL/message/stack; reject missing, coerced or partial pairs.
    const ownedErrorLocation=(kind,event,reason)=>{
        try{
            if(kind!=='error' && (reason===null || (typeof reason!=='object' && typeof reason!=='function')))return {line:0,column:0};
            const line=kind==='error'?event.lineno:reason.line;
            if(typeof line!=='number' || !Number.isSafeInteger(line) || line<1 || line>1048576)return {line:0,column:0};
            const column=kind==='error'?event.colno:reason.column;
            if(typeof column!=='number' || !Number.isSafeInteger(column) || column<1 || column>16777216)return {line:0,column:0};
            return {line,column};
        }catch{}
        return {line:0,column:0};
    };
    const reportOwnedError=(kind,event)=>{
        if(!privileged || ownedErrorReports++>=12)return;
        try{
            const args={kind};
            if(kind==='error' || kind==='unhandledrejection'){
                let reason;try{reason=kind==='error'?event.error:event.reason;}catch{}
                args.category=ownedErrorNameCategory(reason);
                const location=ownedErrorLocation(kind,event,reason);
                args.line=location.line;args.column=location.column;
            }
            call('runtime.reportPageError',args);
        }catch{}
    };
    // Browser API namespaces are extensible JS objects. Packages such as uBO
    // attach their own translation helpers; doing so grants no native access.
    const i18n={
        getMessage:(name,substitutions)=>{const key=String(name).toLowerCase();const message=Object.hasOwn(locale.messages??{},key)?locale.messages[key]:undefined;if(!message)return '';
            const values=substitutions===undefined?[]:Array.isArray(substitutions)?substitutions:[substitutions];
            if(values.length>256 || values.some(value=>typeof value!=='string' || value.length>65536))throw new TypeError('Invalid localized substitutions');
            const replaceBounded=(text,pattern,replacement)=>{const pieces=[];let size=0,cursor=0,match;
                const append=value=>{size+=value.length;if(size>1048576)throw new RangeError('Localized message exceeds limit');pieces.push(value);};
                while((match=pattern.exec(text))!==null){append(text.slice(cursor,match.index));append(String(replacement(match)));cursor=pattern.lastIndex;}
                append(text.slice(cursor));return pieces.join('');};
            // Firefox LocaleData compiles named placeholders once, then applies
            // numeric/dollar substitutions. Unknown valid names disappear; a
            // dollar run loses its first dollar; $0 stays literal. Never parse
            // named or positional tokens introduced by a caller's substitution.
            const compiled=replaceBounded(String(message.message),/\$([A-Za-z0-9@_]+)\$/g,match=>{
                const placeholder=match[1].toLowerCase();return Object.hasOwn(message.placeholders??{},placeholder)?message.placeholders[placeholder]:'';
            });
            return replaceBounded(compiled,/\$(?:([1-9]\d*)|(\$+))/g,match=>match[1]?String(values[Number(match[1])-1]??''):match[2]);},
        getUILanguage:()=>String(locale.uiLanguage??''),
        getAcceptLanguages:callback=>{const promise=Promise.resolve().then(()=>[...(locale.acceptLanguages??[])]);if(typeof callback==='function'){promise.then(callback);return;}return promise;}
    };
    const event=changed=>{const listeners=new Set();return {api:Object.freeze({addListener:fn=>{if(typeof fn==='function' && !listeners.has(fn)){if(listeners.size===0 && changed)changed(true);listeners.add(fn);}},removeListener:fn=>{if(listeners.has(fn)){if(listeners.size===1 && changed)changed(false);listeners.delete(fn);}},hasListener:fn=>listeners.has(fn),hasListeners:()=>listeners.size!==0}),listeners};};
// Private extension-page listener bridge; actual requests remain suspended in
// the engine and the browser coordinator authorizes every receiver/decision.
const webRequestTokens=new Map();let webRequestNext=0;
const requestCapabilities=privileged?call('webRequest.capabilities',{}):{};
const requestEvent=eventName=>{const listeners=new Map();return Object.freeze({
    addListener:(listener,filter,extraInfoSpec=[])=>{
        if(typeof listener!=='function')throw new TypeError('Expected a request listener');
        if(listeners.has(listener))return;
        if(++webRequestNext>2147483647)throw new Error('Request listener identity limit');
        const listenerToken='wr'+webRequestNext;
        call('webRequest.listen',{eventName,listenerToken,filter,extraInfoSpec});
        listeners.set(listener,listenerToken);webRequestTokens.set(listenerToken,{eventName,listener});
    },
    removeListener:listener=>{const listenerToken=listeners.get(listener);if(listenerToken===undefined)return;call('webRequest.unlisten',{eventName,listenerToken});listeners.delete(listener);webRequestTokens.delete(listenerToken);},
    hasListener:listener=>{const listenerToken=listeners.get(listener);return listenerToken!==undefined && call('webRequest.has',{eventName,listenerToken})===true;},
    hasListeners:()=>listeners.size>0
});};
const responseFilters=new Map();let responseFilterNext=0;
const responseFilterTerminal=status=>['closed','disconnected','failed'].includes(status);
const filterResponseData=requestId=>{
    if(typeof requestId!=='string' || requestId.length===0 || requestId.length>256)throw new TypeError('Expected a native web request ID');
    if(responseFilters.size>=64 || ++responseFilterNext>2147483647)throw new Error('Too many response filters');
    const filterToken='rf'+responseFilterNext;
    const accepted=call('responseFilter.create',{requestId,filterToken});
    if(accepted?.filterToken!==filterToken)throw new Error('The response filter was not accepted');
    // Input acknowledgement is transport credit, independent of output writes.
    // An extension may keep bytes until onstop, then write a replacement body.
    const filter=new EventTarget(),record={filter,filterToken,status:'uninitialized',error:'',resumeStatus:'transferringdata',handlers:Object.create(null)};
    const active=()=>{if(record.status==='uninitialized' || responseFilterTerminal(record.status))throw new Error('The response filter is '+record.status);};
    Object.defineProperties(filter,{
        status:{get:()=>record.status,enumerable:true},error:{get:()=>record.error,enumerable:true},
        write:{value:data=>{
            active();let bytes;
            if(data instanceof ArrayBuffer)bytes=new Uint8Array(data);
            else if(data instanceof Uint8Array)bytes=new Uint8Array(data.buffer,data.byteOffset,data.byteLength);
            else throw new TypeError('Response output must be an ArrayBuffer or Uint8Array');
            if(bytes.byteLength>33554432)throw new RangeError('A response filter write exceeds 32 MiB');
            for(let offset=0;offset<bytes.length;offset+=32768){
                const part=bytes.subarray(offset,offset+32768);let binary='';
                for(let at=0;at<part.length;at+=8192)binary+=String.fromCharCode(...part.subarray(at,at+8192));
                call('responseFilter.write',{filterToken,dataBase64:btoa(binary)});
            }
        },enumerable:true},
        close:{value:()=>{active();call('responseFilter.close',{filterToken});record.status='closed';responseFilters.delete(filterToken);},enumerable:true},
        disconnect:{value:()=>{active();call('responseFilter.disconnect',{filterToken});record.status='disconnected';responseFilters.delete(filterToken);},enumerable:true},
        suspend:{value:()=>{active();if(record.status==='suspended')return;call('responseFilter.suspend',{filterToken});record.resumeStatus=record.status;record.status='suspended';},enumerable:true},
        resume:{value:()=>{active();if(record.status!=='suspended')return;call('responseFilter.resume',{filterToken});record.status=record.resumeStatus;},enumerable:true}
    });
    for(const name of ['start','data','stop','error'])Object.defineProperty(filter,'on'+name,{enumerable:true,get:()=>record.handlers[name]??null,set:value=>{record.handlers[name]=typeof value==='function'?value:null;}});
    responseFilters.set(filterToken,record);return filter;
};
const requestEvents=['onBeforeRequest',...(requestCapabilities.authentication?['onAuthRequired']:[]),...(requestCapabilities.headers?['onBeforeSendHeaders','onSendHeaders','onHeadersReceived','onResponseStarted','onBeforeRedirect','onCompleted','onErrorOccurred']:[])];
// Expose only request classes actually delivered by this Windows engine.
// Unsupported WebSockets/worker paths must not masquerade as working events.
const ResourceType=Object.freeze(Object.fromEntries(['main_frame','sub_frame','stylesheet','script','image','font','xmlhttprequest','media','other'].map(value=>[value.toUpperCase(),value])));
const webRequest=Object.freeze({ResourceType,MAX_HANDLER_BEHAVIOR_CHANGED_CALLS_PER_10_MINUTES:20,handlerBehaviorChanged:callback=>deferredCall('webRequest.handlerBehaviorChanged',{},callback,()=>undefined),...Object.fromEntries(requestEvents.map(name=>[name,requestEvent(name)])),...(requestCapabilities.responseData?{filterResponseData}:{})});
const deliverResponseFilter=message=>{
    if(message.type!=='responseFilter.event')return false;
    if(!privileged)return true;
    const record=responseFilters.get(message.filterToken);if(!record)return true;
    const name=message.eventName;if(!['start','data','stop','error'].includes(name))return true;
    try{
        if(responseFilterTerminal(record.status))return true;
        if(name==='start')record.status='transferringdata';
        if(name==='stop')record.status='finishedtransferringdata';
        if(name==='error'){record.status='failed';record.error=String(message.error??'The native response filter failed').slice(0,4096);responseFilters.delete(message.filterToken);}
        const event=new Event(name);
        if(name==='data'){
            if(typeof message.dataBase64!=='string' || message.dataBase64.length>87384)throw new Error('Invalid native response chunk');
            const binary=atob(message.dataBase64),bytes=new Uint8Array(binary.length);for(let i=0;i<binary.length;i++)bytes[i]=binary.charCodeAt(i);
            Object.defineProperty(event,'data',{value:bytes.buffer,enumerable:true});
        }
        // EventTarget invokes registered listeners; on* has the same receiver.
        record.filter.dispatchEvent(event);try{record.handlers[name]?.call(record.filter,event);}catch{}
    }catch(error){
        record.status='failed';record.error=String(error?.message??error).slice(0,4096);responseFilters.delete(message.filterToken);
        try{call('responseFilter.abort',{filterToken:message.filterToken});}catch{}
    }finally{
        if(typeof message.chunkToken==='string')try{call('responseFilter.ack',{filterToken:message.filterToken,chunkToken:message.chunkToken});}catch{}
    }
    return true;
};
const deliverWebRequest=message=>{
    if(message.type!=='webRequest.beforeRequest' && message.type!=='webRequest.event')return false;
    if(!privileged)return true;
    const registered=webRequestTokens.get(message.listenerToken),eventName=message.eventName??'onBeforeRequest';
    const listener=registered?.eventName===eventName?registered.listener:null;
    const answer={requestToken:message.requestToken,listenerToken:message.listenerToken};
    Promise.resolve().then(()=>{
        if(!listener)throw new Error('The request listener is no longer registered');
        if(eventName==='onAuthRequired' && message.asyncBlocking){
            // Firefox128+ callback mode ignores the listener's return value.
            // One callback wins; host/native deadlines settle forgotten replies.
            return new Promise((resolve,reject)=>{let answered=false;const done=value=>{if(!answered){answered=true;resolve(value);}};
                try{const ignored=listener(message.details,done);if(ignored && typeof ignored.then==='function')Promise.resolve(ignored).catch(()=>{});}catch(error){reject(error);}});
        }
        return listener(message.details);
    }).then(result=>{if(message.blocking)call('webRequest.reply',{...answer,result:result??null});},error=>{if(message.blocking)call('webRequest.reply',{...answer,error:eventName==='onAuthRequired'?'The authentication listener failed.':String(error?.message??error).slice(0,4096)});}).catch(()=>{});
    return true;
};

    const externalEvents=Object.fromEntries(['onMessageExternal','onConnectExternal'].map(name=>[name,event(enabled=>call('runtime.listenExternal',{name,enabled}))]));
    const onMessage=event(),onConnect=event(),storageChanged=event(),localChanged=event(),syncChanged=event(),sessionChanged=event(),managedChanged=event(),pending=new Map(),ports=new Map();
    // The engine supplies the actual closed author ShadowRoot. Its isolated-
    // world getter excludes user-agent roots and leaves website prototypes alone.
    // Root/normal worlds without that native property do not claim this API.
    const closedShadowGetter=globalThis.__fluentExtensionRole==='content' && typeof Element==='function' ? Object.getOwnPropertyDescriptor(Element.prototype,'openOrClosedShadowRoot')?.get : undefined;
    const dom=typeof closedShadowGetter==='function' ? Object.freeze({openOrClosedShadowRoot:element=>Reflect.apply(closedShadowGetter,element,[])}) : undefined;
    const tabsEvents=Object.fromEntries(['onCreated','onUpdated','onRemoved','onActivated','onMoved'].map(name=>[name,event(enabled=>call('tabs.listen',{name,enabled}))]));
    const actionClicked=event(enabled=>call('action.listen',{enabled}));
    const windowFocusChanged=event(enabled=>call('windows.listenFocus',{enabled}));
    const windowLifecycle=Object.fromEntries(['onCreated','onRemoved'].map(name=>[name,event(enabled=>call('windows.listen',{name:'windows.'+name,enabled}))]));
    const commandEvent=event(enabled=>call('commands.listen',{enabled}));
    const alarmEvent=event(enabled=>call('alarms.listen',{enabled}));
    const lifecycleEvents=Object.fromEntries(['onInstalled','onStartup','onUpdateAvailable','onSuspend','onSuspendCanceled'].map(name=>[name,event(enabled=>call('runtime.listenLifecycle',{name,enabled}))]));
    const permissionEvents=Object.fromEntries(['onAdded','onRemoved'].map(name=>[name,event(enabled=>call('permissions.listen',{name,enabled}))]));
    const themeUpdated=event(enabled=>call('theme.listen',{enabled}));
    const menuClicked=event(enabled=>call(menuPrefix+'.listen',{enabled})),menuShown=event(enabled=>call(menuPrefix+'.listen',{enabled,event:'shown'})),menuHidden=event(enabled=>call(menuPrefix+'.listen',{enabled,event:'hidden'}));
    const voidCall=(method,args,callback)=>{const result=asyncCall(method,args,typeof callback==='function'?()=>callback():undefined);return result?.then(()=>undefined);};
    const uninstallURL=(url='',callback)=>{
        if(typeof url==='function'){callback=url;url='';}
        const promise=Promise.resolve().then(()=>{if(typeof url!=='string')throw new TypeError('Uninstall URL must be a string');return call('runtime.setUninstallURL',{url});}).then(()=>undefined);
        if(typeof callback==='function'){promise.then(()=>callback(),error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}return promise;
    };
    // Fixed client receipts travel on the existing asynchronous owned-page
    // notification channel. They neither grant API authority nor expose a
    // request/response value; the host independently authenticates and caps them.
    // Retired detailed per-message popup receipts after functional repair.
    // Bounded host aggregates/timings remain; callback behavior is unchanged.
    const startupClientPopup=false;
    const startupClientJSONParse=JSON.parse;
    let startupClientReports=0,startupClientExhausted=false;
    const startupClientTag=value=>{
        switch(value){
            case 'config:one':return {kind:'config',sample:'one'};case 'config:two':return {kind:'config',sample:'two'};case 'config:three':return {kind:'config',sample:'three'};case 'config:four':return {kind:'config',sample:'four'};
            case 'restore:one':return {kind:'restore',sample:'one'};case 'restore:two':return {kind:'restore',sample:'two'};case 'restore:three':return {kind:'restore',sample:'three'};case 'restore:four':return {kind:'restore',sample:'four'};
            case 'active-tab:one':return {kind:'active-tab',sample:'one'};case 'active-tab:two':return {kind:'active-tab',sample:'two'};case 'active-tab:three':return {kind:'active-tab',sample:'three'};case 'active-tab:four':return {kind:'active-tab',sample:'four'};
        }
    };
    const startupClientRequest=(method,encoded)=>{
        if(!startupClientPopup || method!=='runtime.sendMessage')return;
        // Inspect the already serialized request, not a second access to an
        // extension-controlled name getter. No other request field is emitted.
        try{const request=startupClientJSONParse(encoded);if(request?.extensionId!=null && request.extensionId!=='')return;switch(request?.message?.name){
            case 'get-popup-config':return {kind:'config',sample:'none'};
            case 'get-popup-restore-point':return {kind:'restore',sample:'none'};
            case 'get-active-tab':return {kind:'active-tab',sample:'none'};
        }}catch{}
    };
    const startupClientReport=(receipt,phase)=>{
        if(!startupClientPopup || !receipt)return;
        try{
            if(startupClientReports>=64){if(startupClientExhausted)return;startupClientExhausted=true;phase='budget-exhausted';}
            else ++startupClientReports;
            call('runtime.startupClient',{kind:receipt.kind,sample:receipt.sample,phase});
        }catch{} // A failed diagnostic never changes callback/reply behavior.
    };
    // Only admitted config samples enter this independent four-row observer.
    // Capture intrinsics before extension scripts; inspect own data descriptors
    // of the native JSON response, never getters/prototypes/nested config values.
    const popupCallbackDescriptor=Object.getOwnPropertyDescriptor;
    const popupCallbackArray=Array.isArray,popupCallbackApply=Reflect.apply;
    const popupCallbackOwn=Object.prototype.hasOwnProperty;
    let popupCallbackSeen=0;
    const popupCallbackType=value=>{
        if(value===undefined)return 'undefined';if(value===null)return 'null';
        switch(typeof value){case 'object':return popupCallbackArray(value)?'array':'object';case 'string':return 'string';case 'number':return 'number';case 'boolean':return 'boolean';default:return 'unsupported';}
    };
    const popupCallbackInput=(receipt,value,hasValue)=>{
        try{
            if(!startupClientPopup || !receipt || receipt.kind!=='config')return;
            let bit;switch(receipt.sample){case 'one':bit=1;break;case 'two':bit=2;break;case 'three':bit=4;break;case 'four':bit=8;break;default:return;}
            if(popupCallbackSeen&bit)return;popupCallbackSeen|=bit;
            const outer=popupCallbackType(value);let tag='missing',data='missing';
            if(outer==='object' || outer==='array'){
                const typeDescriptor=popupCallbackDescriptor(value,'type'),dataDescriptor=popupCallbackDescriptor(value,'data');
                if(typeDescriptor){
                    if(!popupCallbackApply(popupCallbackOwn,typeDescriptor,['value']))tag='unsupported';
                    else switch(typeDescriptor.value){case 'Success':tag='success';break;case 'Error':tag='error';break;case 'NoListener':tag='no-listener';break;default:tag='other';}
                }
                if(dataDescriptor)data=popupCallbackApply(popupCallbackOwn,dataDescriptor,['value'])?popupCallbackType(dataDescriptor.value):'unsupported';
            }
            call('runtime.startupClient',{kind:'config',sample:receipt.sample,phase:'input',outer,tag,data,lastError:lastError===undefined?'absent':'present',route:hasValue?'fulfilled':'error'});
        }catch{} // Advisory metadata must preserve callback identity/arity/errors.
    };
    const startupClientInvoke=(receipt,callback,value,hasValue)=>{
        popupCallbackInput(receipt,value,hasValue);
        try{const result=hasValue?callback(value):callback();startupClientReport(receipt,'reply-returned');return result;}
        catch(error){startupClientReport(receipt,'reply-threw');throw error;}
    };
    const deferredCall=(method,args,callback,transform=value=>value)=>{
        let startupReceipt;
        const promise=Promise.resolve().then(()=>{
            let ack,ackRejected=false;
            try{
                const encoded=JSON.stringify(args);startupReceipt=startupClientRequest(method,encoded);
                const reply=JSON.parse(native(method,encoded));
                if(!reply.ok){ackRejected=true;startupClientReport(startupReceipt,'ack-rejected');throw new Error(reply.error);}
                ack=reply.result;
            }catch(error){if(!ackRejected)startupClientReport(startupReceipt,'ack-threw');throw error;}
            if(!ack || typeof ack.pendingId!=='string'){startupClientReport(startupReceipt,'ack-rejected');return ack;}
            const tag=startupClientPopup?startupClientTag(ack.startupGate):undefined;
            if(startupReceipt){if(tag && tag.kind===startupReceipt.kind)startupReceipt=tag;else startupClientReport(startupReceipt,'tag-mismatch');}
            else if(tag)startupReceipt=tag; // Only the admitted host trace supplies this tag.
            return new Promise((resolve,reject)=>{const timer=method==='tabs.remove'?undefined:setTimeout(()=>{pending.delete(ack.pendingId);startupClientReport(startupReceipt,'timeout');reject(new Error('Extension message timed out'));},30000);pending.set(ack.pendingId,{resolve,reject,timer,startupGate:startupReceipt});startupClientReport(startupReceipt,'registered');});
        }).then(transform);
        if(typeof callback==='function'){promise.then(value=>startupClientInvoke(startupReceipt,callback,value,true),error=>{lastError=Object.freeze({message:String(error.message)});try{startupClientInvoke(startupReceipt,callback,undefined,false);}finally{lastError=undefined;}});return;}return promise;
    };
    // Read an actual same-root Blob, not a URL admitted by string. Ordinary
    // fetch(blob:) is subject to this private page's unchanged connect-src CSP.
    const downloadAccess=privileged && typeof __fluentExtensionGetViewsV1==='function';
    const downloadChanged=event(enabled=>call('downloads.listen',{enabled}));
    const downloadPumps=new Map(),downloadBlobs=new Map();let downloadBlobBytes=0,downloadTrackingReady=false;
    const DownloadBytes=globalThis.Uint8Array,DownloadURL=globalThis.URL;
    const downloadApply=Reflect.apply,downloadDefine=Object.defineProperty,downloadDescriptor=Object.getOwnPropertyDescriptor;
    const downloadMapGet=Map.prototype.get,downloadMapSet=Map.prototype.set,downloadMapDelete=Map.prototype.delete,downloadMapClear=Map.prototype.clear;
    const downloadMapSize=downloadDescriptor(Map.prototype,'size').get,downloadString=String.prototype.concat,downloadToPrimitive=Symbol.toPrimitive;
    const downloadURLHref=downloadAccess && DownloadURL.prototype?downloadDescriptor(DownloadURL.prototype,'href')?.get:null;
    const downloadBlobSize=downloadAccess?downloadDescriptor(Blob.prototype,'size').get:null;
    const downloadBlobSlice=downloadAccess?Blob.prototype.slice:null,downloadBlobStream=downloadAccess?Blob.prototype.stream:null;
    const downloadGetReader=downloadAccess?ReadableStream.prototype.getReader:null;
    const downloadRead=downloadAccess?ReadableStreamDefaultReader.prototype.read:null;
    const downloadCancel=downloadAccess?ReadableStreamDefaultReader.prototype.cancel:null;
    const downloadRelease=downloadAccess?ReadableStreamDefaultReader.prototype.releaseLock:null;
    const downloadEncode=globalThis.btoa.bind(globalThis),downloadCharacter=String.fromCharCode;
    const downloadMaximum=64*1024*1024,downloadChunk=65536,downloadTrackedCount=64,downloadTrackedBytes=128*1024*1024;
    const getDownloadBlob=url=>downloadApply(downloadMapGet,downloadBlobs,[url]);
    const forgetDownloadBlob=url=>{const prior=getDownloadBlob(url);if(prior){downloadApply(downloadMapDelete,downloadBlobs,[url]);downloadBlobBytes-=prior.size;}};
    if(downloadAccess){
        const create=downloadDescriptor(DownloadURL,'createObjectURL'),revoke=downloadDescriptor(DownloadURL,'revokeObjectURL');
        try{
            // Proxy preserves the target's native call/construct behavior,
            // length/name and property descriptor flags. Tracking is ancillary:
            // an untrackable/quota-excess URL retains its native result/effect.
            const wrappedCreate=new Proxy(create.value,{apply(target,receiver,args){
                const url=downloadApply(target,receiver,args);
                try{
                    const blob=args[0],size=downloadApply(downloadBlobSize,blob,[]);
                    if(typeof url==='string' && Number.isSafeInteger(size) && size>=0 && !getDownloadBlob(url)
                        && downloadApply(downloadMapSize,downloadBlobs,[])<downloadTrackedCount && size<=downloadTrackedBytes-downloadBlobBytes){
                        downloadApply(downloadMapSet,downloadBlobs,[url,{blob,size}]);downloadBlobBytes+=size;
                    }
                }catch{}return url;
            }});
            const wrappedRevoke=new Proxy(revoke.value,{apply(target,receiver,args){
                let key=args[0],passed=args;
                if(args.length && typeof key!=='string'){
                    // Let the native call perform argument/context validation
                    // first. Its DOMString conversion invokes this once; the
                    // original value receives the same string-hint conversion.
                    const original=key;passed=[{[downloadToPrimitive](){key=downloadApply(downloadString,'',[original]);return key;}},...args.slice(1)];
                }
                const result=downloadApply(target,receiver,passed);
                try{if(typeof key==='string'){
                    if(getDownloadBlob(key))forgetDownloadBlob(key);
                    else if(downloadURLHref){try{forgetDownloadBlob(downloadApply(downloadURLHref,new DownloadURL(key),[]));}catch{}}
                }}catch{}return result;
            }});
            downloadDefine(DownloadURL,'createObjectURL',{...create,value:wrappedCreate});
            downloadDefine(DownloadURL,'revokeObjectURL',{...revoke,value:wrappedRevoke});downloadTrackingReady=true;
        }catch{
            try{if(create)downloadDefine(DownloadURL,'createObjectURL',create);if(revoke)downloadDefine(DownloadURL,'revokeObjectURL',revoke);}catch{}
            downloadApply(downloadMapClear,downloadBlobs,[]);downloadBlobBytes=0;
        }
    }
    const downloadBase64=bytes=>{let value='';for(let index=0;index<bytes.length;index++)value+=downloadCharacter(bytes[index]);return downloadEncode(value);};
    const stopDownloadPump=state=>{
        state.stopped=true;state.blob=null;forgetDownloadBlob(state.url);
        if(state.reader)try{downloadApply(downloadCancel,state.reader,[]).catch(()=>{});}catch{}
    };
    if(downloadAccess){
        const addPageListener=EventTarget.prototype.addEventListener;
        downloadApply(addPageListener,globalThis,['pagehide',event=>{
            if(!event.isTrusted)return;
            downloadApply(downloadMapClear,downloadBlobs,[]);downloadBlobBytes=0;
            for(const state of downloadPumps.values()){stopDownloadPump(state);try{call('downloads.abort',{grant:state.grant});}catch{}}
        }]);
    }
    const pumpDownload=async state=>{
        let total=0;
        try{
            call('downloads.arm',{grant:state.grant});
            do{
                if(state.stopped)throw new Error('The Blob download was stopped.');
                const segmentEnd=Math.min(total+downloadChunk,state.expected),segmentBytes=segmentEnd-total;
                // This pinned Blob.stream producer queues native data eagerly.
                // Read one real 64KiB Blob slice at a time so its native queue,
                // JS reader and acknowledged host buffer all remain bounded.
                const segment=downloadApply(downloadBlobSlice,state.blob,[total,segmentEnd]);
                state.reader=downloadApply(downloadGetReader,downloadApply(downloadBlobStream,segment,[]),[]);let received=0;
                for(;;){
                    const read=await downloadApply(downloadRead,state.reader,[]);
                    if(state.stopped)throw new Error('The Blob download was stopped.');
                    if(read.done)break;
                    const bytes=read.value;
                    if(!(bytes instanceof DownloadBytes) || bytes.byteLength>downloadChunk || received+bytes.byteLength>segmentBytes)throw new Error('The native Blob stream exceeds its bounds.');
                    if(!bytes.byteLength)continue;
                    const acknowledged=await deferredCall('downloads.chunk',{grant:state.grant,offset:total,dataBase64:downloadBase64(bytes)});
                    total+=bytes.byteLength;received+=bytes.byteLength;if(acknowledged?.offset!==total)throw new Error('The native download acknowledgement differs.');
                }
                downloadApply(downloadRelease,state.reader,[]);state.reader=null;
                if(received!==segmentBytes)throw new Error('The native Blob slice length differs.');
            }while(total<state.expected);
            if(state.stopped)throw new Error('The Blob download was stopped.');
            await deferredCall('downloads.finish',{grant:state.grant,total});
        }catch{
            try{call('downloads.abort',{grant:state.grant});}catch{}stopDownloadPump(state);
        }finally{
            clearTimeout(state.timer);downloadPumps.delete(state.id);state.blob=null;
            if(state.reader)try{downloadApply(downloadRelease,state.reader,[]);}catch{}
        }
    };
    const startDownload=async options=>{
        if(!downloadAccess || !downloadTrackingReady || !options || typeof options!=='object' || Array.isArray(options))throw new TypeError('Expected supported Blob download options in a private extension root.');
        for(const key of Object.keys(options))if(!['url','filename','saveAs','conflictAction'].includes(key))throw new TypeError('This download option is not implemented.');
        const url=options.url,filename=options.filename,saveAs=options.saveAs,conflict=options.conflictAction;
        if(typeof url!=='string' || typeof filename!=='string')throw new TypeError('Only a captured Blob URL with an explicit filename is implemented.');
        if(saveAs!==undefined && saveAs!==false || conflict!==undefined && conflict!=='uniquify')throw new TypeError('This download picker or conflict policy is not implemented.');
        const entry=getDownloadBlob(url);
        if(!entry)throw new TypeError('This Blob URL was not captured in this extension root or exceeded its tracking quota.');
        const expected=downloadApply(downloadBlobSize,entry.blob,[]);
        if(!Number.isSafeInteger(expected) || expected!==entry.size || expected>downloadMaximum)throw new Error('The native Blob exceeds its size bound.');
        const state={id:null,grant:null,url,blob:entry.blob,expected,reader:null,stopped:false,timer:null};
        state.timer=setTimeout(()=>{stopDownloadPump(state);if(state.grant)try{call('downloads.abort',{grant:state.grant});}catch{}},120000);
        try{
            const admitted=await deferredCall('downloads.begin',{filename,expected});
            if(!Number.isSafeInteger(admitted?.id) || admitted.id<1 || typeof admitted.grant!=='string')throw new Error('The native download admission is invalid.');
            state.id=admitted.id;state.grant=admitted.grant;
            if(state.stopped)throw new Error('The Blob download was stopped.');
            downloadPumps.set(state.id,state);
            // A fresh task follows the public ID's Promise/callback microtasks.
            setTimeout(()=>pumpDownload(state),0);return state.id;
        }catch(error){
            clearTimeout(state.timer);stopDownloadPump(state);if(state.grant)try{call('downloads.abort',{grant:state.grant});}catch{}throw error;
        }
    };
    const downloads=Object.freeze({
        download:(options,callback)=>{if(callback!==undefined && typeof callback!=='function')return Promise.reject(new TypeError('Expected an optional download callback.'));const promise=Promise.resolve().then(()=>startDownload(options));if(callback!==undefined){promise.then(callback,error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}return promise;},
        cancel:(downloadId,callback)=>deferredCall('downloads.cancel',{downloadId},callback,()=>undefined),
        onChanged:downloadChanged.api
    });

    const dns=Object.freeze({resolve:(hostname,flags=[],callback)=>{if(typeof flags==='function'){callback=flags;flags=[];}return deferredCall('dns.resolve',{hostname,flags},callback);}});
    // This Navigator wrapper belongs to this authenticated extension world.
    // Ordinary page worlds, inherited blank frames and the future extension-
    // frame principal are not promoted. Host native facts/grants are final.
    if(privileged || globalThis.__fluentExtensionRole==='content' && globalThis.isSecureContext && location.protocol==='https:'){
        const writeText=function(text){
            if(arguments.length===0 || typeof text==='symbol')return Promise.reject(new TypeError('Clipboard writeText requires text.'));
            let value;try{value=String(text);}catch(error){return Promise.reject(error);}
            if(value.length>65536)return Promise.reject(new DOMException('Clipboard text exceeds the 64 Ki character limit.','QuotaExceededError'));
            return deferredCall('clipboard.writeText',{text:value},undefined,()=>undefined);
        };
        Object.defineProperty(navigator,'clipboard',{value:Object.freeze({writeText}),configurable:false});
    }
    const privacyEvents=new Map();
    const privacySetting=setting=>{const token='privacy:'+setting;const changed=event(enabled=>call('privacy.listen',{setting,enabled,token}));privacyEvents.set(token,{setting,changed});
        const read=(method,details,callback,transform=value=>value)=>{if(typeof details==='function'){callback=details;details={};}return deferredCall(method,{setting,details:details??{}},callback,transform);};
        return Object.freeze({get:(details={},callback)=>read('privacy.get',details,callback),set:(details,callback)=>read('privacy.set',details,callback),clear:(details={},callback)=>read('privacy.clear',details,callback),onChange:changed.api});
    };
    const privacy=Object.freeze({network:Object.freeze({networkPredictionEnabled:privacySetting('network.networkPredictionEnabled'),webRTCIPHandlingPolicy:privacySetting('network.webRTCIPHandlingPolicy')}),websites:Object.freeze({hyperlinkAuditingEnabled:privacySetting('websites.hyperlinkAuditingEnabled')}),services:Object.freeze({passwordSavingEnabled:privacySetting('services.passwordSavingEnabled'),autofillEnabled:privacySetting('services.autofillEnabled')})});
    // getSelf is available without management permission. The host separately
    // authorizes profile enumeration and theme mutation on every call.
    const management=Object.freeze({getSelf:callback=>deferredCall('management.getSelf',{},callback),getAll:callback=>deferredCall('management.getAll',{},callback),setEnabled:(id,enabled,callback)=>deferredCall('management.setEnabled',{id,enabled},callback,()=>undefined)});
    // Namespace publication is separate from implementing these dispatchers.
    // Only the authenticated host can report a reviewed declarative backend;
    // the existing host still returns no such capability by default.
    const declarativeNetRequest=Object.freeze({
        updateSessionRules:(options,callback)=>deferredCall('declarativeNetRequest.updateSessionRules',{options},callback,()=>undefined),
        getSessionRules:callback=>deferredCall('declarativeNetRequest.getSessionRules',{},callback),
        getEnabledRulesets:callback=>deferredCall('declarativeNetRequest.getEnabledRulesets',{},callback)
    });
    const idleChanged=event(enabled=>call('idle.listen',{enabled}));
    const idle=Object.freeze({queryState:(seconds,callback)=>deferredCall('idle.queryState',{seconds},callback),setDetectionInterval:seconds=>{call('idle.setDetectionInterval',{seconds});},onStateChanged:idleChanged.api});
    const notificationEvents=Object.fromEntries(['onClicked','onButtonClicked','onClosed'].map(eventName=>[eventName,event(enabled=>call('notifications.listen',{eventName,enabled}))]));
    const notifications=Object.freeze({
        create:(notificationId,options,callback)=>{if(typeof notificationId!=='string'){callback=options;options=notificationId;notificationId='';}return deferredCall('notifications.create',{notificationId,options},callback);},
        update:(notificationId,options,callback)=>deferredCall('notifications.update',{notificationId,options},callback),
        clear:(notificationId,callback)=>deferredCall('notifications.clear',{notificationId},callback),getAll:callback=>deferredCall('notifications.getAll',{},callback),
        ...Object.fromEntries(Object.entries(notificationEvents).map(([name,record])=>[name,record.api]))});
    const navigationTokens=new Map();let navigationNext=0;
    const navigationEvent=eventName=>{const listeners=new Map();return Object.freeze({
        addListener:(listener,filter)=>{if(typeof listener!=='function')throw new TypeError('Expected a navigation listener');if(listeners.has(listener))return;if(++navigationNext>2147483647)throw new Error('Navigation listener identity limit');const listenerToken='nav'+navigationNext;call('webNavigation.listen',{eventName,listenerToken,...(filter===undefined?{}:{filter})});listeners.set(listener,listenerToken);navigationTokens.set(listenerToken,{eventName,listener});},
        removeListener:listener=>{const listenerToken=listeners.get(listener);if(listenerToken===undefined)return;call('webNavigation.unlisten',{eventName,listenerToken});listeners.delete(listener);navigationTokens.delete(listenerToken);},
        hasListener:listener=>{const listenerToken=listeners.get(listener);return listenerToken!==undefined && call('webNavigation.has',{eventName,listenerToken})===true;},hasListeners:()=>listeners.size>0
    });};
    const webNavigation=Object.freeze({...Object.fromEntries(['onBeforeNavigate','onCommitted','onDOMContentLoaded','onCompleted','onErrorOccurred','onHistoryStateUpdated','onReferenceFragmentUpdated','onCreatedNavigationTarget'].map(name=>[name,navigationEvent(name)])),getFrame:(details,callback)=>deferredCall('webNavigation.getFrame',details,callback),getAllFrames:(details,callback)=>deferredCall('webNavigation.getAllFrames',details,callback)});
    const validPortInvocationToken=(value,prefix)=>{
        if(typeof value!=='string' || value.length>96)return false;
        const parts=value.split(':');
        if(parts.length!==3 || parts[0]!==prefix || !/^[a-f0-9]{32}$/.test(parts[1]) || !/^[1-9][0-9]{0,19}$/.test(parts[2]))return false;
        const ordinal=BigInt(parts[2]);return ordinal<=18446744073709551615n;
    };
    const makePort=(portId,name,sender,framePort=false)=>{const onMessage=event(),onDisconnect=event();let connected=true,portError;
        // Sender metadata is a JS snapshot. Packages may discard it after
        // checking the sender; authority stays in the host's private Port map.
        const port={name:name||'',sender,get error(){return portError;},onMessage:onMessage.api,onDisconnect:onDisconnect.api,
            postMessage:message=>{
                if(!connected)throw new Error('Port is disconnected');
                if(!framePort){call('runtime.postMessage',{portId,message});return;}
                // Reserve order and worst-case bytes before call's JSON
                // encoding can invoke a guest toJSON and reenter another post.
                const reservation=call('runtime.portReserve',{portId});
                if(!validPortInvocationToken(reservation?.token,'efr1'))throw new Error('Invalid extension Port reservation');
                const token=reservation.token;
                try{call('runtime.portCommit',{portId,token,message});}
                catch(error){
                    // The host cancels only a still-uncommitted slot. A
                    // delivered/accepted message cannot recycle wire credit.
                    try{call('runtime.portCancel',{portId,token});}catch{}
                    throw error;
                }
            },
            disconnect:()=>{if(connected){connected=false;ports.delete(portId);call('runtime.disconnect',{portId});}}};
        ports.set(portId,{port,onMessage,onDisconnect,markDisconnected:error=>{connected=false;portError=error?Object.freeze({message:String(error)}):undefined;}});return port;
    };
    const local=Object.freeze({get:(keys=null,cb)=>{if(typeof keys==='function'){cb=keys;keys=null;}return asyncCall('storage.local.get',keys,cb);},set:(data,cb)=>voidCall('storage.local.set',data,cb),remove:(keys,cb)=>voidCall('storage.local.remove',keys,cb),clear:(cb)=>voidCall('storage.local.clear',null,cb),onChanged:localChanged.api});
    // This separate durable replica has Firefox's item/byte quotas. It does
    // not imply that this browser has an account or a cloud sync provider.
    const sync=Object.freeze({QUOTA_BYTES:102400,QUOTA_BYTES_PER_ITEM:8192,MAX_ITEMS:512,
        get:(keys=null,cb)=>{if(typeof keys==='function'){cb=keys;keys=null;}return asyncCall('storage.sync.get',keys,cb);},
        getBytesInUse:(keys=null,cb)=>{if(typeof keys==='function'){cb=keys;keys=null;}return asyncCall('storage.sync.getBytesInUse',keys,cb);},getKeys:cb=>asyncCall('storage.sync.getKeys',null,cb),
        set:(data,cb)=>voidCall('storage.sync.set',data,cb),remove:(keys,cb)=>voidCall('storage.sync.remove',keys,cb),clear:cb=>voidCall('storage.sync.clear',null,cb),onChanged:syncChanged.api});
    const sessionJSON=value=>{
        const ancestors=new Set();let units=0;
        const visit=(item,depth)=>{
            if(depth>28)throw new TypeError('Session storage JSON is too deep.');
            if(item===null || typeof item==='boolean')return item;
            if(typeof item==='number'){if(!Number.isFinite(item))throw new TypeError('Session storage requires finite numbers.');return item;}
            if(typeof item==='string'){units+=item.length;if(units>10485760)throw new TypeError('Session storage request exceeds its bound.');return item;}
            if(typeof item!=='object' || ancestors.has(item))throw new TypeError('Only acyclic JSON session storage values are implemented.');
            const array=Array.isArray(item);if(!array && Object.getPrototypeOf(item)!==Object.prototype && Object.getPrototypeOf(item)!==null)throw new TypeError('This session storage value type is not implemented.');
            const keys=Reflect.ownKeys(item);if(keys.length>65537 || keys.some(key=>typeof key!=='string'))throw new TypeError('Too many or unsupported storage keys.');
            ancestors.add(item);let result;
            if(array){if(item.length>65536 || Object.keys(item).length!==item.length)throw new TypeError('Sparse/decorated storage arrays are not implemented.');result=[];for(let i=0;i<item.length;i++){if(!Object.hasOwn(item,i))throw new TypeError('Sparse storage arrays are not implemented.');result.push(visit(item[i],depth+1));}}
            else{result=Object.create(null);for(const key of keys){units+=key.length;if(units>10485760)throw new TypeError('Storage keys exceed their bound.');result[key]=visit(item[key],depth+1);}}
            ancestors.delete(item);return result;
        };return visit(value,0);
    };
    const sessionCall=(method,args,callback,voidResult=false)=>{
        const promise=Promise.resolve().then(()=>call('storage.session.'+method,sessionJSON(args))).then(value=>voidResult?undefined:value);
        if(typeof callback==='function'){promise.then(value=>callback(value),error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}return promise;
    };
    const session=Object.freeze({QUOTA_BYTES:10485760,
        get:(keys=null,cb)=>{if(typeof keys==='function'){cb=keys;keys=null;}return sessionCall('get',keys,cb);},
        getKeys:cb=>sessionCall('getKeys',null,cb),getBytesInUse:(keys=null,cb)=>{if(typeof keys==='function'){cb=keys;keys=null;}return sessionCall('getBytesInUse',keys,cb);},
        set:(data,cb)=>sessionCall('set',data,cb,true),remove:(keys,cb)=>sessionCall('remove',keys,cb,true),clear:cb=>sessionCall('clear',null,cb,true),onChanged:sessionChanged.api});
    const managed=Object.freeze({get:(keys=null,cb)=>{if(typeof keys==='function'){cb=keys;keys=null;}return deferredCall('storage.managed.get',keys,cb);},
        getBytesInUse:(keys=null,cb)=>{if(typeof keys==='function'){cb=keys;keys=null;}return asyncCall('storage.managed.getBytesInUse',keys,cb);},
        set:(data,cb)=>voidCall('storage.managed.set',data,cb),remove:(keys,cb)=>voidCall('storage.managed.remove',keys,cb),clear:cb=>voidCall('storage.managed.clear',null,cb),onChanged:managedChanged.api});
    const emitStorageChange=(changes,area)=>{
        if((area==='session' || area==='managed') && !privileged)return;
        for(const listener of storageChanged.listeners){try{listener(changes,area);}catch{}}
        const selected={local:localChanged,sync:syncChanged,session:sessionChanged,managed:managedChanged}[area];
        if(selected)for(const listener of selected.listeners){try{listener(changes);}catch{}}
    };
    let sessionChangeTransfer;
    const receiveSessionChange=message=>{
        if(!privileged || message.area!=='session' || typeof message.transfer!=='string' || message.transfer.length>128 || !Number.isInteger(message.index) || !Number.isInteger(message.count) || message.count<1 || message.count>384 || typeof message.text!=='string' || message.text.length>65536)return;
        if(message.index===0){if(sessionChangeTransfer)clearTimeout(sessionChangeTransfer.timer);const record={id:message.transfer,count:message.count,index:0,size:0,parts:[]};record.timer=setTimeout(()=>{if(sessionChangeTransfer===record)sessionChangeTransfer=undefined;},30000);sessionChangeTransfer=record;}
        const record=sessionChangeTransfer;
        if(!record || record.id!==message.transfer || record.count!==message.count || record.index!==message.index || record.size+message.text.length>25165824)return;
        record.parts.push(message.text);record.size+=message.text.length;record.index++;
        if(record.index!==record.count)return;clearTimeout(record.timer);sessionChangeTransfer=undefined;
        try{const changes=JSON.parse(record.parts.join(''));if(changes && typeof changes==='object' && !Array.isArray(changes))emitStorageChange(changes,'session');}catch{}
    };
    // Admission stays in the trusted input callback so native gesture state is
    // captured before returning a Promise. Human permission review has no JS
    // timeout; host cancellation and document/package retirement settle it.
    const requestPermissions=(request,callback)=>{let promise;try{const ack=call('permissions.request',request);promise=ack && typeof ack.pendingId==='string'?new Promise((resolve,reject)=>pending.set(ack.pendingId,{resolve,reject,timer:undefined})):Promise.resolve(ack);}catch(error){promise=Promise.reject(error);}if(typeof callback==='function'){promise.then(value=>callback(value),error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}return promise;};
    const permissions=Object.freeze({getAll:cb=>asyncCall('permissions.getAll',{},cb),contains:(request,cb)=>asyncCall('permissions.contains',request,cb),request:requestPermissions,remove:(request,cb)=>deferredCall('permissions.remove',request,cb),onAdded:permissionEvents.onAdded.api,onRemoved:permissionEvents.onRemoved.api});
// Integration fragment for ExtensionAdapter.cpp's private bootstrap closure.
// Place declarations before the extensible runtime object; spread
// `...(privileged ? nativeRuntimeMethods : {})` into that runtime literal.
// At the beginning of __fluentExtensionEvent's authorized event body add:
// `if(nativeMessagingEvent(message))return;`
// Uses existing private call/event/lastError helpers, not page globals.
const nativeMessagePending=new Map(),nativeMessagingPorts=new Map();
const nativeMessageValue=value=>{
    const json=JSON.stringify(value);
    if(json===undefined)throw new TypeError('Native messages must be JSON serializable');
    return JSON.parse(json);
};
const nativeRuntimeMethods={
    sendNativeMessage:(application,message,callback)=>{
        const promise=Promise.resolve().then(()=>{
            if(!privileged || typeof application!=='string')throw new TypeError('A native application name is required');
            const ack=call('nativeMessaging.send',{application,message:nativeMessageValue(message)});
            return new Promise((resolve,reject)=>{
                const timer=setTimeout(()=>{nativeMessagePending.delete(ack.pendingId);reject(new Error('Native application did not respond'));},31000);
                nativeMessagePending.set(ack.pendingId,{resolve,reject,timer});
            });
        });
        if(typeof callback==='function'){
            promise.then(value=>callback(value),error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;
        }
        return promise;
    },
    connectNative:application=>{
        if(!privileged || typeof application!=='string')throw new TypeError('A native application name is required');
        const ack=call('nativeMessaging.connect',{application});
        const onMessage=event(),onDisconnect=event();let connected=true,portError;
        const port=Object.freeze({name:application,sender:undefined,get error(){return portError;},onMessage:onMessage.api,onDisconnect:onDisconnect.api,
            postMessage:message=>{if(!connected)throw new Error('Native port is disconnected');call('nativeMessaging.postMessage',{portId:ack.portId,message:nativeMessageValue(message)});},
            disconnect:()=>{if(!connected)return;connected=false;nativeMessagingPorts.delete(ack.portId);call('nativeMessaging.disconnect',{portId:ack.portId});}
        });
        nativeMessagingPorts.set(ack.portId,{port,onMessage,onDisconnect,disconnected:error=>{connected=false;portError=error?Object.freeze({message:String(error)}):undefined;}});
        return port;
    }
};
const nativeMessagingEvent=message=>{
    if(!privileged || !['native.message.result','native.port.message','native.port.disconnect'].includes(message.type))return false;
    if(message.type==='native.message.result'){
        const awaiting=nativeMessagePending.get(message.requestId);if(!awaiting)return true;
        nativeMessagePending.delete(message.requestId);clearTimeout(awaiting.timer);
        if(message.error)awaiting.reject(new Error(String(message.error)));else awaiting.resolve(message.response);
        return true;
    }
    const state=nativeMessagingPorts.get(message.portId);if(!state)return true;
    if(message.type==='native.port.message'){
        try{for(const listener of state.onMessage.listeners){try{listener(message.message,state.port);}catch{}}}
        finally{
            // One acknowledged frame at a time gives the native pipe actual
            // renderer backpressure rather than an unbounded IPC message queue.
            try{call('nativeMessaging.ack',{portId:message.portId,deliveryId:message.deliveryId});}catch{}
        }
    }
    else{
        nativeMessagingPorts.delete(message.portId);state.disconnected(message.error);
        if(message.error)lastError=Object.freeze({message:String(message.error)});
        try{for(const listener of state.onDisconnect.listeners){try{listener(state.port);}catch{}}}finally{lastError=undefined;}
    }
    return true;
};

    const runtime={...(privileged?nativeRuntimeMethods:{}),...(privileged?{onMessageExternal:externalEvents.onMessageExternal.api,onConnectExternal:externalEvents.onConnectExternal.api}:{}),id:call('runtime.id',null),getManifest:()=>call('runtime.getManifest',null),getURL:(path='')=>call('runtime.getURL',{path:String(path)}),get lastError(){return lastError;},onMessage:onMessage.api,onConnect:onConnect.api,
        ...(privileged?{getBrowserInfo:()=>asyncCall('runtime.getBrowserInfo',null),getPlatformInfo:callback=>asyncCall('runtime.getPlatformInfo',null,callback),openOptionsPage:callback=>deferredCall('runtime.openOptionsPage',{},callback,()=>undefined),onInstalled:lifecycleEvents.onInstalled.api,onStartup:lifecycleEvents.onStartup.api,onUpdateAvailable:lifecycleEvents.onUpdateAvailable.api,onSuspend:lifecycleEvents.onSuspend.api,onSuspendCanceled:lifecycleEvents.onSuspendCanceled.api,setUninstallURL:uninstallURL}:{}),
        sendMessage:(...values)=>{const callback=typeof values.at(-1)==='function'?values.pop():undefined;let extensionId,message,options;const isOptions=value=>value==null || typeof value==='object' && !Array.isArray(value) && Object.keys(value).every(key=>key==='includeTlsChannelId');if(values.length>=3 || values.length===2 && typeof values[0]==='string' && !isOptions(values[1])){[extensionId,message,options]=values;}else{[message,options]=values;}return deferredCall('runtime.sendMessage',{message,extensionId,options},callback);},
        connect:(extensionId,connectInfo)=>{if(typeof extensionId==='object' || extensionId===undefined){connectInfo=extensionId||{};extensionId=undefined;}const name=connectInfo?.name||'';const result=call('runtime.connect',{name,extensionId});return makePort(result.portId,name,undefined,result.framePort===true);}};
    // Extension-local symbols/properties are allowed; captured native binding
    // and host Document/owner/grant checks still authorize every real API call.
    Object.defineProperty(runtime,'id',{value:runtime.id,writable:false,configurable:false,enumerable:true});
    Object.defineProperty(runtime,'lastError',{get:()=>lastError,configurable:false,enumerable:true});
    // Admit mutations synchronously, before returning a Promise/callback. A
    // genuine popup can call tabs.create/update and immediately window.close.
    // Only copied primitive fields enter JSON; caller toJSON is never invoked.
    const tabCall=(method,values)=>{
        const inputs=[...values],callback=typeof inputs.at(-1)==='function'?inputs.pop():undefined;let promise;
        try {
            const creating=method==='tabs.create';
            if(creating?inputs.length!==1:inputs.length<1 || inputs.length>2)throw new TypeError('Expected tab properties and optional callback');
            const explicitId=!creating && inputs.length===2;
            const tabId=explicitId?inputs[0]:undefined;
            if(explicitId && (!Number.isInteger(tabId) || tabId<=0 || tabId>2147483647))throw new TypeError('Expected a positive tab ID');
            const details=inputs[creating || !explicitId?0:1];
            if(!details || typeof details!=='object' || Array.isArray(details))throw new TypeError('Tab properties must be an object');
            const normalized=Object.create(null);
            for(const key of Reflect.ownKeys(details)) {
                if(typeof key!=='string')throw new TypeError('Symbol tab properties are not implemented');
                if(!(creating?['url','active','pinned','index','windowId','openerTabId']:['url','active','pinned','muted']).includes(key))throw new TypeError('This tab property is not implemented');
                const value=details[key];if(value===undefined)continue;
                if(key==='url'){if(typeof value!=='string')throw new TypeError('Expected a tab URL string');}
                else if(['active','pinned','muted'].includes(key)){if(typeof value!=='boolean')throw new TypeError('Expected a tab boolean');}
                else if(!Number.isInteger(value) || value>2147483647 || (key==='index'?value<0:key==='windowId'?value!==-2 && value<=0:value<=0))throw new TypeError('Expected a bounded tab integer');
                normalized[key]=value;
            }
            const args=creating?{createProperties:normalized}:{tabId,updateProperties:normalized};
            const ack=call(method,args);
            promise=ack && typeof ack.pendingId==='string'?new Promise((resolve,reject)=>{
                const timer=setTimeout(()=>{pending.delete(ack.pendingId);reject(new Error('Extension message timed out'));},30000);
                pending.set(ack.pendingId,{resolve,reject,timer});
            }):Promise.resolve(ack);
        }catch(error){promise=Promise.reject(error);}
        if(typeof callback==='function'){promise.then(value=>callback(value),error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}return promise;
    };
    const tabs=Object.freeze({...Object.fromEntries(Object.entries(tabsEvents).map(([name,value])=>[name,value.api])),
        ...Object.fromEntries(['insertCSS','removeCSS'].map(name=>[name,(...values)=>{const callback=typeof values.at(-1)==='function'?values.pop():undefined;let tabId,details;if(typeof values[0]==='number'){[tabId,details]=values;}else{[details]=values;}return deferredCall('tabs.'+name,{tabId,details},callback?()=>callback():undefined,()=>undefined);} ])),
        executeScript:(...values)=>{const callback=typeof values.at(-1)==='function'?values.pop():undefined;let tabId,details;if(typeof values[0]==='number'){[tabId,details]=values;}else{[details]=values;}return deferredCall('tabs.executeScript',{tabId,details},callback,result=>Array.isArray(result)?result.map(item=>item.undefinedMarker?undefined:item.value):result);},
        query:(queryInfo={},callback)=>deferredCall('tabs.query',{queryInfo},callback),get:(tabId,callback)=>deferredCall('tabs.get',{tabId},callback),getCurrent:callback=>deferredCall('tabs.getCurrent',{},callback,value=>value===null?undefined:value),
        create:(...values)=>tabCall('tabs.create',values),
        update:(...values)=>tabCall('tabs.update',values),
        remove:(tabIds,callback)=>deferredCall('tabs.remove',{tabIds:Array.isArray(tabIds)?tabIds:[tabIds]},callback),
        move:(tabIds,moveProperties,callback)=>deferredCall('tabs.move',{tabIds:Array.isArray(tabIds)?tabIds:[tabIds],moveProperties},callback,value=>Array.isArray(tabIds)?value:value?.[0]),
        reload:(...values)=>{const callback=typeof values.at(-1)==='function'?values.pop():undefined;let tabId,reloadProperties;if(typeof values[0]==='number'){[tabId,reloadProperties]=values;}else{[reloadProperties]=values;}return deferredCall('tabs.reload',{tabId,reloadProperties:reloadProperties||{}},callback);},
        sendMessage:(tabId,message,options,callback)=>{if(typeof options==='function'){callback=options;options=undefined;}return deferredCall('tabs.sendMessage',{tabId,message,options:options||{}},callback);},
        connect:(tabId,connectInfo={})=>{const result=call('tabs.connect',{tabId,connectInfo});return makePort(result.portId,connectInfo?.name||'',undefined,result.framePort===true);}});
    // Functions are serialized explicitly; JSON must never silently drop func,
    // coerce nonfinite arguments, or invoke a caller's toJSON hook.
    const scriptingClone=value=>{let nodes=0,bytes=0;const seen=new Set();const copy=(item,depth=0)=>{
        if(depth>32 || ++nodes>16384)throw new TypeError('Scripting arguments exceed the structure limit');
        if(item===null || typeof item==='boolean')return item;
        if(typeof item==='number'){if(!Number.isFinite(item))throw new TypeError('Scripting numbers must be finite');return item;}
        if(typeof item==='string'){bytes+=item.length;if(bytes>1048576)throw new TypeError('Scripting arguments exceed the string limit');return item;}
        if(typeof item!=='object' || seen.has(item))throw new TypeError('Scripting arguments must contain JSON values');
        if(!Array.isArray(item) && Object.getPrototypeOf(item)!==Object.prototype && Object.getPrototypeOf(item)!==null)throw new TypeError('Unsupported scripting argument object');
        seen.add(item);let result;if(Array.isArray(item)){if(item.length>16384 || Object.keys(item).length!==item.length)throw new TypeError('Scripting arrays must be dense');result=[];for(let i=0;i<item.length;i++){if(!Object.hasOwn(item,i))throw new TypeError('Scripting arrays must be dense');result.push(copy(item[i],depth+1));}}
        else{result=Object.create(null);for(const key of Reflect.ownKeys(item)){if(typeof key!=='string')throw new TypeError('Symbol scripting properties are unsupported');const entry=item[key];if(entry===undefined)continue;bytes+=key.length;result[key]=copy(entry,depth+1);}}
        seen.delete(item);return result;
    };return copy(value);};
    const scriptingCall=(method,details,callback)=>{let args;try{
        if(!details || typeof details!=='object' || Array.isArray(details))throw new TypeError('Scripting properties must be an object');
        if(method==='executeScript'){
            const allowed=['target','files','func','args','injectImmediately','world'];const normalized=Object.create(null);
            for(const key of Reflect.ownKeys(details)){if(typeof key!=='string' || !allowed.includes(key))throw new TypeError('Unsupported scripting injection property');const value=details[key];if(value===undefined)continue;if(key==='func'){if(typeof value!=='function')throw new TypeError('func must be a function');let source=Function.prototype.toString.call(value);if(source.includes('[native code]') || source.length>1048576)throw new TypeError('Only serializable JavaScript functions are supported');if(/^(?:async\s+)?\*?[A-Za-z_$][\w$]*\s*\([^)]*\)\s*\{/.test(source) && !/^(?:async\s+)?function\b/.test(source))source=source.replace(/^(async\s+)?(\*)?/,(_,asyncPrefix='',generator='')=>asyncPrefix+'function'+generator+' ');normalized.functionSource=source;}else normalized[key]=scriptingClone(value);}
            args=normalized;
        }else args=scriptingClone(details);
    }catch(error){const failure=Promise.reject(error);if(typeof callback==='function'){failure.catch(error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}return failure;}
        return deferredCall('scripting.'+method,args,callback,method==='executeScript'?results=>results.map(value=>{const result={frameId:value.frameId,result:value.undefinedMarker?undefined:value.result};if(value.documentId!==undefined)result.documentId=value.documentId;return result;}):method==='getRegisteredContentScripts'?value=>value:()=>undefined);
    };
    const scripting=Object.freeze({
        executeScript:(details,callback)=>scriptingCall('executeScript',details,callback),
        insertCSS:(details,callback)=>scriptingCall('insertCSS',details,callback),removeCSS:(details,callback)=>scriptingCall('removeCSS',details,callback),
        registerContentScripts:(scripts,callback)=>scriptingCall('registerContentScripts',{scripts},callback),updateContentScripts:(scripts,callback)=>scriptingCall('updateContentScripts',{scripts},callback),
        unregisterContentScripts:(filter={},callback)=>{if(typeof filter==='function'){callback=filter;filter={};}return scriptingCall('unregisterContentScripts',{filter},callback);},
        getRegisteredContentScripts:(filter={},callback)=>{if(typeof filter==='function'){callback=filter;filter={};}return scriptingCall('getRegisteredContentScripts',{filter},callback);}
    });
    // Admit browser mutations synchronously before the caller can immediately
    // close its action widget. Execution and replies remain asynchronous; the
    // host owns the admitted intent independently of that widget's endpoint.
    const windowCall=(method,values)=>{
        const inputs=[...values],callback=typeof inputs.at(-1)==='function'?inputs.pop():undefined;let promise;
        try{
            const creating=method==='windows.create';if(inputs.length!==(creating?1:2))throw new TypeError('Expected window properties and optional callback');
            const details=inputs[creating?0:1];if(!details || typeof details!=='object' || Array.isArray(details))throw new TypeError('Window properties must be an object');
            const normalized=Object.create(null);
            for(const key of Reflect.ownKeys(details)){
                if(typeof key!=='string')throw new TypeError('Symbol window properties are not implemented');
                if(!(creating?['type','url','width','height','focused']:['focused']).includes(key))throw new TypeError('This window property is not implemented: '+key);
                const value=details[key];if(value===undefined)continue;
                if(key==='width' || key==='height'){if(!Number.isInteger(value) || value<100 || value>4096)throw new TypeError('Expected a bounded integer window size');}
                else if(key==='focused'){if(value!==true)throw new TypeError('Only focused:true is implemented');}
                else if(typeof value!=='string')throw new TypeError('Expected a window string');normalized[key]=value;
            }
            if(!creating && (!Number.isInteger(inputs[0]) || inputs[0]<=0 || inputs[0]>2147483647))throw new TypeError('Expected a positive window ID');
            const args=creating?{createData:normalized}:{windowId:inputs[0],updateInfo:normalized};
            const ack=call(method,args);promise=ack && typeof ack.pendingId==='string'?new Promise((resolve,reject)=>{
            const timer=setTimeout(()=>{pending.delete(ack.pendingId);reject(new Error('Extension message timed out'));},30000);
            pending.set(ack.pendingId,{resolve,reject,timer});
        }):Promise.resolve(ack);}catch(error){promise=Promise.reject(error);}
        if(typeof callback==='function'){promise.then(value=>callback(value),error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}return promise;
    };
    const windowQuery=(method,values)=>{
        const inputs=[...values],callback=typeof inputs.at(-1)==='function'?inputs.pop():undefined;let args;
        try{
            const byId=method==='windows.get';if(inputs.length>(byId?2:1) || byId && inputs.length===0)throw new TypeError('Unexpected window query arguments');
            if(byId && (!Number.isInteger(inputs[0]) || inputs[0]!==-2 && (inputs[0]<=0 || inputs[0]>2147483647)))throw new TypeError('Expected a window ID');
            const info=inputs[byId?1:0],normalized=Object.create(null);
            if(info!==undefined){
                if(info===null || typeof info!=='object' || Array.isArray(info))throw new TypeError('Window query options must be an object');
                for(const key of Reflect.ownKeys(info)){
                    if(typeof key!=='string' || !['populate','windowTypes'].includes(key))throw new TypeError('Unknown window query option');
                    const value=info[key];if(value===undefined)continue;
                    if(key==='populate'){if(typeof value!=='boolean')throw new TypeError('Expected populate boolean');normalized.populate=value;}
                    else {if(!Array.isArray(value) || value.length>5)throw new TypeError('Expected bounded window types');normalized.windowTypes=Array.from(value,type=>{if(!['normal','popup','panel','app','devtools'].includes(type))throw new TypeError('Unknown window type');return type;});}
                }
            }
            args=byId?{windowId:inputs[0],getInfo:normalized}:{getInfo:normalized};
        }catch(error){const rejected=Promise.reject(error);if(callback){rejected.catch(failure=>{lastError=Object.freeze({message:String(failure.message)});try{callback();}finally{lastError=undefined;}});return;}return rejected;}
        return deferredCall(method,args,callback);
    };
    const windows=Object.freeze({WINDOW_ID_NONE:-1,WINDOW_ID_CURRENT:-2,onFocusChanged:windowFocusChanged.api,onCreated:windowLifecycle.onCreated.api,onRemoved:windowLifecycle.onRemoved.api,
        get:(...values)=>windowQuery('windows.get',values),getAll:(...values)=>windowQuery('windows.getAll',values),getCurrent:(...values)=>windowQuery('windows.getCurrent',values),getLastFocused:(...values)=>windowQuery('windows.getLastFocused',values),
        create:(...values)=>windowCall('windows.create',values),update:(...values)=>windowCall('windows.update',values)});
    const commands=Object.freeze({getAll:callback=>asyncCall('commands.getAll',{},callback),update:(details,callback)=>deferredCall('commands.update',details,callback,()=>undefined),reset:(name,callback)=>deferredCall('commands.reset',{name},callback,()=>undefined),onCommand:commandEvent.api});
    // Firefox grants this namespace through manifest:commands. Content worlds
    // never receive it, and the host independently rechecks every request.
    const commandAccess=privileged && Object.hasOwn(runtime.getManifest(),'commands');
    const alarmAccess=privileged && (runtime.getManifest().permissions??[]).includes('alarms');
    const themeAccess=privileged && (runtime.getManifest().permissions??[]).includes('theme');
    const menuPermissions=runtime.getManifest().permissions??[],contextMenuAccess=privileged && menuPermissions.includes('contextMenus'),menuAccess=privileged && menuPermissions.includes('menus');
    const menuPrefix=contextMenuAccess?'contextMenus':'menus',persistentMenus=!!runtime.getManifest().background && runtime.getManifest().background.persistent!==false;
    const menuId=id=>{if(typeof id!=='string' && !(Number.isInteger(id) && id>0 && id<=2147483647))throw new TypeError('Expected a menu item ID');return id;};
    const menuProperties=(properties,creating=false)=>{
        if(!properties || typeof properties!=='object' || Array.isArray(properties))throw new TypeError('Menu properties must be an object');
        const raw={...properties},normalized=Object.create(null);
        // Validate before JSON can erase a function/symbol/undefined selector or
        // turn a nonfinite ID into null. Unknown fields never silently vanish.
        for(const key of Object.keys(raw)){
            const value=raw[key];
            if(!['title','type','parentId','contexts','enabled','visible','checked','documentUrlPatterns','targetUrlPatterns',...(creating?['id']:[])].includes(key))throw new TypeError('This menu property is not implemented: '+key);
            if(value===undefined)continue;
            if(key==='id'){if(value!==null && typeof value!=='string')throw new TypeError('An explicitly supplied menu create ID must be a string');}
            else if(key==='parentId')menuId(value);
            else if(['title','type'].includes(key)){if(typeof value!=='string')throw new TypeError('Expected a menu string');}
            else if(['enabled','visible','checked'].includes(key)){if(typeof value!=='boolean')throw new TypeError('Expected a menu boolean');}
            else if(!Array.isArray(value) || value.length>32 || value.some(item=>typeof item!=='string'))throw new TypeError('Expected a bounded menu string array');
            normalized[key]=Array.isArray(value)?[...value]:value;
        }
        return normalized;
    };
    const menuVoid=(operation,args,callback)=>{if(callback!==undefined && typeof callback!=='function')throw new TypeError('Expected an optional callback');return voidCall(menuPrefix+'.'+operation,args,callback);};
    const menus=Object.freeze({onClicked:menuClicked.api,onShown:menuShown.api,onHidden:menuHidden.api,ACTION_MENU_TOP_LEVEL_LIMIT:6,refresh:callback=>menuVoid('refresh',{},callback),
        create:(...values)=>{
            if(values.length>2)throw new TypeError('Expected menu properties and optional callback');const[properties,callback]=values;if(callback!==undefined && typeof callback!=='function')throw new TypeError('Expected an optional callback');
            const normalized=menuProperties(properties,true);let id=normalized.id??null;
            if(id!==null && typeof id!=='string')throw new TypeError('An explicitly supplied menu create ID must be a string');
            if(id===null && persistentMenus)id=call(menuPrefix+'.allocateId',{});normalized.id=id;
            // Firefox create returns the ID immediately. Commit/duplicate or
            // missing-event-page-ID errors arrive in its zero-argument callback.
            const promise=Promise.resolve().then(()=>call(menuPrefix+'.create',{properties:normalized}));
            promise.then(()=>{if(typeof callback==='function')callback();},error=>{lastError=Object.freeze({message:String(error.message)});try{if(typeof callback==='function')callback();else if(typeof console!=='undefined')console.warn('Extension menu creation failed: '+error.message);}finally{lastError=undefined;}});
            return id;
        },
        update:(id,properties,callback)=>menuVoid('update',{id:menuId(id),properties:menuProperties(properties)},callback),
        remove:(id,callback)=>menuVoid('remove',{id:menuId(id)},callback),removeAll:callback=>menuVoid('removeAll',{},callback)});
    const themeCall=(method,values)=>{
        const args=[...values],callback=typeof args.at(-1)==='function'?args.pop():undefined;
        const promise=Promise.resolve().then(()=>{
            let windowId,details;
            if(method==='update'){if(args.length===1){[details]=args;}else if(args.length===2){[windowId,details]=args;}else throw new TypeError('Expected theme details and optional window ID');}
            else{if(args.length>1)throw new TypeError('Expected an optional window ID');[windowId]=args;}
            if(windowId!==undefined && (!Number.isInteger(windowId) || windowId!==1))throw new TypeError('Only browser window 1 is supported');
            if(method==='update' && (!details || typeof details!=='object' || Array.isArray(details)))throw new TypeError('Theme details must be an object');
            const request={};if(windowId!==undefined)request.windowId=windowId;if(method==='update')request.details=details;
            return deferredCall('theme.'+method,request);
        }).then(value=>method==='getCurrent'?value:undefined);
        if(typeof callback==='function'){promise.then(value=>{if(method==='getCurrent')callback(value);else callback();},error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}return promise;
    };
    const theme=Object.freeze({getCurrent:(...args)=>themeCall('getCurrent',args),onUpdated:themeUpdated.api,...(themeAccess?{update:(...args)=>themeCall('update',args),reset:(...args)=>themeCall('reset',args)}:{})});
    // Validate before JSON encoding can turn NaN/Infinity into null or erase
    // undefined fields. The UI owner independently checks types, quota and role.
    const alarmCall=(method,values)=>{
        const args=[...values],callback=typeof args.at(-1)==='function'?args.pop():undefined;
        const promise=Promise.resolve().then(()=>{
            let name='',info;
            if(method==='create'){
                if(args.length===1){[info]=args;}else if(args.length===2){[name,info]=args;}else throw new TypeError('Expected alarm information and optional name');
                if(name===undefined)name='';
                if(!info || typeof info!=='object' || Array.isArray(info))throw new TypeError('Alarm information must be an object');
                const normalized={};
                for(const key of Object.keys(info)){
                    if(!['when','delayInMinutes','periodInMinutes'].includes(key))throw new TypeError('This alarm information field is not implemented');
                    const value=info[key];if(value===undefined)continue;
                    if(typeof value!=='number' || !Number.isFinite(value))throw new TypeError('Alarm timing must be a finite number');normalized[key]=value;
                }
                info=normalized;
            }else if(method==='get' || method==='clear'){
                if(args.length>1)throw new TypeError('Expected an optional alarm name');if(args.length && args[0]!==undefined)name=args[0];
            }else if(args.length)throw new TypeError('This alarm method takes no arguments');
            if(typeof name!=='string')throw new TypeError('Alarm name must be a string');
            const result=call('alarms.'+method,method==='create'?{name,alarmInfo:info}:method==='get' || method==='clear'?{name}:{});
            return method==='create' || method==='clearAll'?undefined:method==='get' && result===null?undefined:result;
        });
        if(callback){promise.then(value=>method==='create' || method==='clearAll'?callback():callback(value),error=>{lastError=Object.freeze({message:String(error.message)});try{callback();}finally{lastError=undefined;}});return;}
        return promise;
    };
    const alarms=Object.freeze({...Object.fromEntries(['create','get','getAll','clear','clearAll'].map(method=>[method,(...values)=>alarmCall(method,values)])),onAlarm:alarmEvent.api});
    const contentScripts=Object.freeze({register:options=>deferredCall('contentScripts.register',{options},undefined,result=>{
        if(!result || typeof result.registrationId!=='string')throw new Error('Invalid content script registration');
        const registrationId=result.registrationId;let unregistered=false;
        // Public handles retire before awaiting the host, as in Firefox. A
        // concurrent/repeated call rejects even if the first host call fails;
        // browser-owned cleanup remains independently idempotent.
        return Object.freeze({unregister:async()=>{
            if(unregistered)throw new Error('Content script already unregistered');
            unregistered=true;
            await deferredCall('contentScripts.unregister',{registrationId},undefined,()=>undefined);
        }});
    })});
    const action=Object.freeze({onClicked:actionClicked.api,
        getUserSettings:(...args)=>{if(args.length>1 || args.length===1 && typeof args[0]!=='function')return Promise.reject(new TypeError('Expected no action settings arguments or an optional callback.'));return deferredCall('action.getUserSettings',{},args[0]);},
        ...Object.fromEntries(['Title','Popup','BadgeText','BadgeBackgroundColor','BadgeTextColor'].flatMap(name=>[
            ['get'+name,(details={},callback)=>{if(typeof details==='function'){callback=details;details={};}return deferredCall('action.get'+name,{details},callback);}],
            ['set'+name,(details,callback)=>deferredCall('action.set'+name,{details},callback,()=>undefined)]
        ])),
        setIcon:(details,callback)=>deferredCall('action.setIcon',{details},callback,()=>undefined),
        openPopup:(options={},callback)=>{if(typeof options==='function'){callback=options;options={};}return deferredCall('action.openPopup',{options},callback,()=>undefined);}});
    Object.defineProperty(globalThis,'__fluentExtensionDeliver',{value:message=>{
        if(deliverWebRequest(message) || deliverResponseFilter(message))return;
        if(nativeMessagingEvent(message))return;
        if(message.type?.startsWith('background.xhr.')){if(globalThis.__fluentExtensionRole==='background')globalThis.__fluentBackgroundXhrDeliver?.(message);return;}
        if(message.type==='background.fetch.result'){if(globalThis.__fluentExtensionRole==='background')globalThis.__fluentBackgroundFetchDeliver?.(message);return;}
        if(message.type==='downloads.changed'){if(!downloadAccess || !Number.isSafeInteger(message.delta?.id))return;const state=downloadPumps.get(message.delta.id);if(state && message.delta.state?.current==='interrupted')stopDownloadPump(state);for(const listener of [...downloadChanged.listeners]){try{listener(message.delta);}catch(error){reportOwnedError('downloads.changed');}}return;}
        if(message.type==='runtime.reply'){
            const request=pending.get(message.requestId);const tag=startupClientPopup?startupClientTag(message.startupGate):undefined;
            if(request){
                if(request.startupGate){if(!tag || tag.kind!==request.startupGate.kind || tag.sample!==request.startupGate.sample)startupClientReport(request.startupGate,'tag-mismatch');startupClientReport(request.startupGate,'reply-matched');}
                else if(tag)startupClientReport(tag,'tag-mismatch');
                pending.delete(message.requestId);clearTimeout(request.timer);if(message.error)request.reject(new Error(message.error));else request.resolve(message.responseUndefined?undefined:message.response);
            }else if(tag)startupClientReport(tag,'reply-missing');
            return;
        }
        if(message.type==='runtime.message'){
            let responded=false,waiting=false;const respond=(response,error)=>{if(responded)return;responded=true;const answer={requestId:message.requestId};if(error!==undefined)answer.error=error;else if(response===undefined)answer.responseUndefined=true;else answer.response=response;call('runtime.respond',answer);};
            for(const listener of (message.external===true?externalEvents.onMessageExternal:onMessage).listeners){try{const result=listener(message.message,message.sender,value=>respond(value));if(result===true)waiting=true;else if(result && typeof result.then==='function'){waiting=true;Promise.resolve(result).then(value=>respond(value),error=>respond(undefined,String(error)));}else if(result!==undefined && result!==false)respond(result);}catch(error){respond(undefined,String(error));}}
            // No listener in this receiver handled the message. This is not a
            // reply: another privileged page may still provide the response.
            // In contrast, Promise<undefined> or sendResponse() above is an
            // actual handled response and has its own explicit wire marker.
            if(!responded && !waiting){responded=true;call('runtime.respond',{requestId:message.requestId,unhandled:true});}return;
        }
        if(message.type==='storage.sessionChangedChunk'){receiveSessionChange(message);return;}
        if(message.type==='storage.changed'){if(message.area!==undefined && !['local','sync','session','managed'].includes(message.area))return;emitStorageChange(message.changes,message.area??'local');return;}
        if(message.type==='runtime.lifecycle'){if(!privileged)return;const event=lifecycleEvents[message.name];if(event && Array.isArray(message.args))for(const listener of [...event.listeners]){try{listener(...message.args);}catch{}}if(message.name==='onSuspend' && typeof message.suspendToken==='string'){try{call('runtime.suspendHandled',{token:message.suspendToken});}catch{}}return;}
        if(message.type==='permissions.event'){if(!privileged)return;const event=permissionEvents[message.name];if(event && message.permissions && typeof message.permissions==='object')for(const listener of event.listeners){try{listener(message.permissions);}catch{}}return;}
        if(message.type==='theme.updated'){if(!privileged)return;for(const listener of themeUpdated.listeners){try{listener(message.info);}catch{}}return;}
        if(message.type==='menus.shown' || message.type==='menus.hidden'){if(!privileged || !contextMenuAccess && !menuAccess)return;const selected=message.type==='menus.shown'?menuShown:menuHidden;for(const listener of [...selected.listeners]){try{if(message.type==='menus.shown')listener(message.info,message.tab);else listener();}catch{}}return;}
        if(message.type==='menus.clicked'){if(!privileged || !contextMenuAccess && !menuAccess)return;for(const listener of menuClicked.listeners){try{listener(message.info,message.tab);}catch{}}return;}
        if(message.type==='tabs.event'){if(!privileged)return;const event=tabsEvents[message.name];if(event && Array.isArray(message.args))for(const listener of event.listeners){try{listener(...message.args);}catch{}}return;}
        if(message.type==='windows.event'){if(!privileged)return;for(const listener of windowLifecycle[message.name]?.listeners??[]){try{listener(...message.args);}catch{}}return;}
        if(message.type==='windows.focusChanged'){if(!privileged)return;for(const listener of windowFocusChanged.listeners){try{listener(message.windowId);}catch{}}return;}
        if(message.type==='webNavigation.event'){if(!privileged)return;const record=navigationTokens.get(message.listenerToken);if(record?.eventName===message.eventName){try{record.listener(message.details);}catch{}}return;}
        if(message.type==='privacy.changed'){if(!privileged)return;const record=privacyEvents.get(message.token);if(record?.setting===message.setting)for(const listener of record.changed.listeners){try{listener(message.details);}catch{}}return;}
        if(message.type==='notifications.event'){if(!privileged || !Array.isArray(message.args))return;const record=notificationEvents[message.eventName];if(record)for(const listener of record.listeners){try{listener(...message.args);}catch(error){reportOwnedError('notification.'+message.eventName);}}return;}
        if(message.type==='idle.changed'){if(!privileged || !['active','idle','locked'].includes(message.state))return;for(const listener of idleChanged.listeners){try{listener(message.state);}catch(error){reportOwnedError('idle.changed');}}return;}
        if(message.type==='action.clicked'){if(!privileged)return;for(const listener of actionClicked.listeners){try{listener(message.tab,message.info);}catch{}}return;}
        if(message.type==='commands.command'){if(!commandAccess)return;for(const listener of commandEvent.listeners){try{listener(message.name,message.tab);}catch{}}return;}
        if(message.type==='alarms.alarm'){if(!alarmAccess)return;for(const listener of alarmEvent.listeners){try{listener(message.alarm);}catch{}}return;}
        // E2 receipts attest actual dispatch in the real background realm.
        // Ordinary events retain their existing behavior. A receipt never
        // creates a native endpoint or makes a timed-out connection current.
        if(message.type==='runtime.connect'){
            if(message.connectInvocationToken===undefined){const port=makePort(message.portId,message.name,message.sender);for(const listener of (message.external===true?externalEvents.onConnectExternal:onConnect).listeners){try{listener(port);}catch(error){reportOwnedError('port.connect');}}return;}
            const token=message.connectInvocationToken;
            if(!privileged || message.external===true || !validPortInvocationToken(token,'efc1'))return;
            let invocationCount=0;
            try{
                if(ports.has(message.portId))return;
                const port=makePort(message.portId,message.name,message.sender,true);
                // Mutation/reentry during a callback cannot change which
                // listeners observe this accepted connection event.
                const listeners=[...onConnect.listeners];
                for(const listener of listeners){++invocationCount;try{listener(port);}catch(error){reportOwnedError('port.connect');}}
            }finally{
                try{call('runtime.portConnectAck',{portId:message.portId,token,invocationCount});}catch(error){reportOwnedError('port.connectAck');}
            }
            return;
        }
        if(message.type==='port.message' && message.deliveryInvocationToken!==undefined){
            const token=message.deliveryInvocationToken;
            if(!privileged || !validPortInvocationToken(token,'efd1'))return;
            const state=ports.get(message.portId),consumed=!!state;
            try{
                // A connected Port consumes the transport event even with
                // zero listeners. A missing/disconnected Port never does.
                if(state)for(const listener of [...state.onMessage.listeners]){try{listener(message.message,state.port);}catch(error){reportOwnedError('port.message');}}
            }finally{
                try{call('runtime.portDeliveryAck',{portId:message.portId,token,consumed});}catch(error){reportOwnedError('port.deliveryAck');}
            }
            return;
        }
        const state=ports.get(message.portId);if(!state)return;
        if(message.type==='port.message'){for(const listener of state.onMessage.listeners){try{listener(message.message,state.port);}catch(error){reportOwnedError('port.message');}}}
        else if(message.type==='port.disconnect'){ports.delete(message.portId);state.markDisconnected(message.error);if(message.error)lastError=Object.freeze({message:String(message.error)});try{for(const listener of state.onDisconnect.listeners){try{listener(state.port);}catch{}}}finally{lastError=undefined;}}
    },writable:false,configurable:false});
    const complete=globalThis.__fluentExtensionScriptCompleted;
    Object.defineProperty(globalThis,'__fluentExtensionResolveScript',{value:(result,ticket)=>{
        const encode=value=>{let nodes=0,bytes=0;const seen=new Set();const visit=(item,depth=0)=>{
            if(depth>32 || ++nodes>16384)throw new Error('Script result exceeds structure limit');
            if(item===null || typeof item==='boolean')return item;
            if(typeof item==='number'){if(!Number.isFinite(item))throw new Error('Script result number is not finite');return item;}
            if(typeof item==='string'){bytes+=item.length;if(bytes>262144)throw new Error('Script result exceeds string limit');return item;}
            if(typeof item!=='object' || seen.has(item))throw new Error('Script result is not JSON-cloneable');
            if(!Array.isArray(item) && Object.getPrototypeOf(item)!==Object.prototype && Object.getPrototypeOf(item)!==null)throw new Error('Unsupported script result object');
            seen.add(item);let clone;
            if(Array.isArray(item)){if(item.length>16384 || Object.keys(item).length!==item.length)throw new Error('Unsupported sparse or decorated script result array');clone=[];for(let i=0;i<item.length;i++){if(!Object.hasOwn(item,i))throw new Error('Unsupported sparse script result array');clone.push(visit(item[i],depth+1));}}
            else {clone=Object.create(null);for(const key of Object.keys(item)){bytes+=key.length;if(bytes>262144)throw new Error('Script result exceeds key limit');clone[key]=visit(item[key],depth+1);}}
            seen.delete(item);return clone;
        };if(value===undefined)return {undefinedMarker:true};const clone=visit(value);const json=JSON.stringify(clone);if(json.length>262144)throw new Error('Script result exceeds size limit');return {value:JSON.parse(json)};};
        Promise.resolve(result).then(value=>{let outcome;try{outcome=encode(value);}catch(error){outcome={error:String(error.message||error)};}complete(ticket,JSON.stringify(outcome));},error=>complete(ticket,JSON.stringify({error:String(error?.message||error).slice(0,1024)})));
    },writable:false,configurable:false});
    // Deprecated extension.getURL retains the exact runtime URL validation and
    // synchronous result, including in authorized extension content worlds.
    const api={runtime,extension:Object.freeze({getURL:runtime.getURL,inIncognitoContext:false,...(privileged?{...(typeof __fluentExtensionGetViewsV1==='function'?{getViews:(...args)=>__fluentExtensionGetViewsV1(...args)}:{}),isAllowedFileSchemeAccess:cb=>asyncCall('extension.isAllowedFileSchemeAccess',{},cb),isAllowedIncognitoAccess:cb=>{const value=Promise.resolve(false);if(typeof cb==='function'){value.then(cb);return;}return value;}}:{})}),i18n,...(dom?{dom}:{}),...(downloadAccess?{downloads}:{}),...(privileged?{dns,idle,privacy,management,notifications,webNavigation,webRequest,...(requestCapabilities.declarativeHeaders===true?{declarativeNetRequest}:{}),tabs,windows,action,browserAction:action,contentScripts,scripting,permissions,theme,...(contextMenuAccess?{contextMenus:menus}:{}),...(menuAccess?{menus}:{}),...(commandAccess?{commands}:{}),...(alarmAccess?{alarms}:{})}:{}),storage:Object.freeze({local,sync,...(privileged?{session,managed}:{}),onChanged:storageChanged.api})};
    if(privileged)Object.defineProperty(api,'publicSuffix',{enumerable:true,get:()=>call('publicSuffix.available',{})?publicSuffix:undefined});
    Object.freeze(api);
    // Only native-authenticated packaged pages produce these diagnostics. A
    // failing vendor module remains unmodified and its browser-facing error is
    // preserved; only fixed diagnostic categories enter persistent browser logs.
    if(privileged){addEventListener('error',event=>reportOwnedError('error',event));addEventListener('unhandledrejection',event=>reportOwnedError('unhandledrejection',event));for(const method of ['error','trace']){const original=console[method].bind(console);console[method]=(...args)=>{reportOwnedError('console.'+method);return original(...args);};}}
    Object.defineProperty(globalThis,'browser',{value:api,writable:true,configurable:true});
    Object.defineProperty(globalThis,'chrome',{value:api,writable:true,configurable:true});
    return globalThis.__fluentExtensionDeliver;
})())JS";
static void installDocument(Ref page,Ref frame,Ref world,const std::string& id,const std::string& role,const std::string& epoch,const std::string& grantId="",const std::string& navigationId="",const std::string& registrationId="",bool registrationAbout=false) {
    FrameLease frameLease(frame);
    if(role!="content"){
        auto found=registrations.find(page);if(found==registrations.end())throw std::runtime_error("Owned page registration is absent");const auto record=found->second;
        if(record.id!=id || record.role!=role || record.epoch!=epoch || !ownedRegistrationCurrent(page,frame,record))throw std::runtime_error("Owned page logical identity differs from native creation");
    }
    const auto identity=nativeIdentity(page,frame,role!="content");
    for(auto& prior:documents)if(prior->page==page && prior->frame==frame && prior->world==world && !prior->cachedWindow && prior->nativeIdentity!=identity){revokeDocuments(page,frame,nullptr,world,true);break;}
    // A frame/world may also own sealed cached realms. They neither satisfy an
    // active install nor get relabelled with the new Document's identity/grants.
    auto existing=[&](){for(auto& doc:documents)if(doc->page==page && doc->frame==frame && doc->world==world && !doc->cachedWindow && doc->nativeIdentity==identity){if(doc->grantId.empty() && !grantId.empty()){doc->grantId=grantId;doc->navigationId=navigationId;}if(doc->registrationId.empty() && !registrationId.empty()){doc->registrationId=registrationId;doc->registrationAboutBlank=registrationAbout;}return true;}return false;};
    if(existing())return;
    // One page with many frames must not use up the whole process's records.
    auto full=[&](){return documents.size()>=2048 || std::count_if(documents.begin(),documents.end(),[&](const auto& doc){return doc->page==page;})>=1024;};
    if(full())throw std::runtime_error("Extension document limit exceeded");
    auto context=WKBundleFrameGetJavaScriptContextForWorld(frame,world);if(!context)return;ContextLease contextLease(context);if(existing())return;
    if(!nativeIdentityCurrent(page,frame,identity,role!="content"))throw std::runtime_error("Document changed during world acquisition");
    if(!frames.count(frame))frames[frame]=token('f');
    auto doc=std::make_unique<Document>();doc->nativeIdentity=identity;doc->nativeMetadata=nativeCreationJSON(page,frame,role!="content");doc->id=id;doc->role=role;doc->epoch=epoch;doc->page=page;doc->frame=WKRetain(frame);doc->world=world;doc->context=JSGlobalContextRetain(context);
    if(role=="content"){
        doc->windowExtension=WKBundleDOMWindowExtensionCreate(frame,world);
        if(!doc->windowExtension || WKBundleDOMWindowExtensionGetFrame(doc->windowExtension)!=frame || WKBundleDOMWindowExtensionGetScriptWorld(doc->windowExtension)!=world)
            throw std::runtime_error("Native content window lifetime unavailable");
    }
    doc->pageId=pages.at(page);doc->frameId=frames.at(frame);doc->documentId=token('d');
    doc->mainFrame=WKBundleFrameIsMainFrame(frame);doc->grantId=grantId;doc->navigationId=navigationId;doc->registrationId=registrationId;doc->registrationAboutBlank=registrationAbout;
    if(role=="content" && doc->navigationId.empty() && userTabs.count(page))doc->navigationId=trackFrame(page,frame).navigationId;
    if(role=="content")if(auto tab=userTabs.find(page);tab!=userTabs.end()) {
        doc->tabId=tab->second.tabId;doc->windowId=tab->second.windowId;
        if(!doc->mainFrame){auto& children=tab->second.childFrames;if(!children.count(frame)){if(tab->second.nextFrame==std::numeric_limits<int>::max())throw std::runtime_error("Frame identifier limit");children[frame]=++tab->second.nextFrame;}doc->browserFrameId=children.at(frame);}
    }
    if(role!="content"){nativePageBindings.try_emplace(page,configuredOwner+"\n"+configuredOwnerGeneration+"\n"+configuredGeneration);}
    if(role!="content")if(auto owned=registrations.find(page);owned!=registrations.end()) {
        const auto& binding=owned->second;
        // Same-package dashboard panels inherit the native page's logical tab
        // binding, while retaining their own frame/document identity.
        if(binding.id==id && binding.role==role && binding.epoch==epoch){doc->tabId=binding.tabId;doc->windowId=binding.windowId;}
    }
    auto install=[&](const char* key,JSCallback callback){auto name=JSStringCreateWithUTF8CString(key);auto function=JSObjectMakeFunctionWithCallback(context,name,callback);if(!function){JSStringRelease(name);throw std::runtime_error("Could not create extension bridge");}JSValueProtect(context,function);doc->rooted.push_back(function);
        // ReadOnly|DontEnum|DontDelete: script cannot redefine or delete these.
        Ref error=nullptr;JSObjectSetProperty(context,JSContextGetGlobalObject(context),name,function,2|4|8,&error);JSStringRelease(name);if(error)throw std::runtime_error("Could not install extension bridge");return function;};
    doc->request=install("__fluentExtensionRequest",bridge);doc->match=install("__fluentExtensionShouldInject",shouldInject);doc->run=install("__fluentExtensionRunScript",runScript);doc->result=install("__fluentExtensionScriptCompleted",scriptCompleted);doc->registeredRun=install("__fluentExtensionRunRegisteredScripts",runRegisteredScripts);
    if(role!="content" && doc->mainFrame)doc->views=install("__fluentExtensionGetViewsV1",getPrivateViews);
    auto roleName=JSStringCreateWithUTF8CString("__fluentExtensionRole"),roleText=JSStringCreateWithUTF8CString(role.c_str());Ref roleError=nullptr;
    JSObjectSetProperty(context,JSContextGetGlobalObject(context),roleName,JSValueMakeString(context,roleText),2|4|8,&roleError);JSStringRelease(roleName);JSStringRelease(roleText);
    if(roleError)throw std::runtime_error("Could not install owned extension role");
    auto extension=extensionFor(id);if(!extension)throw std::runtime_error("No enabled extension locale");
    auto localeSource=JSStringCreateWithUTF8CString(extension->localeJson.c_str());auto localeValue=JSValueMakeFromJSONString(context,localeSource);JSStringRelease(localeSource);
    if(!localeValue)throw std::runtime_error("Invalid extension locale data");
    auto localeName=JSStringCreateWithUTF8CString("__fluentExtensionLocale");Ref localeError=nullptr;
    JSObjectSetProperty(context,JSContextGetGlobalObject(context),localeName,localeValue,2|4,&localeError);JSStringRelease(localeName);
    if(localeError)throw std::runtime_error("Could not install extension locale data");
    // A property that already exists as an accessor runs its setter in the writes
    // above, which can remove or replace this frame. Check again to publish.
    auto attached=[&](){auto known=frames.find(frame);return pages.count(page) && known!=frames.end() && known->second==doc->frameId && WKBundleFrameGetPage(frame)==page;};
    if(!attached() || WKBundleFrameGetJavaScriptContextForWorld(frame,world)!=context || !attached() || !nativeIdentityCurrent(page,frame,identity,role!="content"))throw std::runtime_error("Document changed during bridge installation");
    if(existing())return;if(full())throw std::runtime_error("Extension document limit exceeded");
    const auto documentId=doc->documentId;const auto privateRoot=role!="content" && doc->mainFrame;const auto initial=copyViewDocument(*doc);
    auto pointer=doc.get();functions[doc->request]=pointer;functions[doc->match]=pointer;functions[doc->run]=pointer;functions[doc->result]=pointer;functions[doc->registeredRun]=pointer;if(doc->views)functions[doc->views]=pointer;documents.push_back(std::move(doc));
    bool ready=false;
    try{
        if(privateRoot){registerPrivateViewRoot(context,initial.request);currentViewDocument(initial,context);}
        // Keep the delivery function natively; event() never reads the global.
        auto deliver=evaluateValue(context,bootstrap);
        if(deliver && JSValueGetType(context,deliver)==5)if(auto current=findDocument(documentId)){JSValueProtect(context,deliver);current->rooted.push_back(deliver);current->deliver=const_cast<Mutable>(deliver);ready=true;}
    }catch(...){retireDocuments([&](const Document& value){return value.documentId==documentId;});throw;}
    // Without its bootstrap a document has no usable API and must not stay live.
    if(!ready){retireDocuments([&](const Document& value){return value.documentId==documentId;});status("Extension API bootstrap failed for "+id);return;}
    if(role=="background" && !evaluate(context,backgroundFetchBootstrap))status("Background fetch bootstrap failed for "+id);
    else if(role=="background" && !evaluate(context,backgroundXhrBootstrap))status("Background XHR bootstrap failed for "+id);
    else status("Extension document ready "+id+" role="+role);
}
static void postJson(const char* name,const std::string& json){auto message=WKStringCreateWithUTF8CString(name),body=WKStringCreateWithUTF8CString(json.c_str());WKBundlePostMessage(bundle,message,body);WKRelease(body);WKRelease(message);}
// Inspected frames can receive a pending grant before an extension world exists.
// Retire their actual normal-world generation independently of Document records;
// provisional requests that retain this context must not revoke its authority.
static void retireFrame(const FrameState& state){
    retireContextMenus(state.page,state.frame);
    revokeMainScriptRunners(state.page,state.frame);
    if(WKBundleFrameIsMainFrame(state.frame)){activeTabGrants.erase(state.page);cancelAutofill(state.page);cancelFormValues(state.page);}
    retireStyles(state.page,state.frame,state.navigationId);
    if(!pages.count(state.page) || !frames.count(state.frame))return;
    std::string extra;auto tab=userTabs.find(state.page);if(tab!=userTabs.end()){
        if(WKBundleFrameIsMainFrame(state.frame))extra=",\"browserFrameId\":0";
        else if(auto child=tab->second.childFrames.find(state.frame);child!=tab->second.childFrames.end())extra=",\"browserFrameId\":"+std::to_string(child->second);
    }
    postJson("FluentExtensions.FrameGone","{\"pageId\":"+quote(pages.at(state.page))+",\"frameId\":"+quote(frames.at(state.frame))+",\"navigationId\":"+quote(state.navigationId)+extra+"}");
}
static std::string operationKey(const std::string& id,const std::string& operation){return id+"\n"+operation;}
static void finishOperation(const std::string& key,const std::string& error=""){
    auto found=scriptOperations.find(key);if(found==scriptOperations.end())return;
    auto operation=std::move(found->second);scriptOperations.erase(found);
    std::string results="[";for(auto& target:operation.targets){if(!target.done)continue;if(results.size()>1)results+=",";auto value=target.result;results+="{\"frameId\":"+quote(target.frameId)+",\"browserFrameId\":"+std::to_string(target.browserFrameId);if(!target.documentId.empty())results+=",\"documentId\":"+quote(target.documentId);if(value.size()>1)results+=","+value.substr(1,value.size()-2);results+="}";}results+="]";
    postJson("FluentExtensions.ScriptResult","{\"operationId\":"+quote(operation.operationId)+",\"id\":"+quote(operation.id)+",\"pageId\":"+quote(pages.count(operation.page)?pages.at(operation.page):"")+",\"results\":"+results+(error.empty()?"":",\"error\":"+quote(error))+"}");
}
static void cancelScripts(Ref page,Ref frame,const std::string* id){
    cancelStyles(page,frame,id);
    std::vector<std::string> keys;for(auto& pair:scriptOperations)if(pair.second.page==page && (!id || pair.second.id==*id) && (!frame || std::any_of(pair.second.targets.begin(),pair.second.targets.end(),[&](const ScriptTarget& target){return target.frame==frame;})))keys.push_back(pair.first);
    for(auto& key:keys)finishOperation(key,"Script execution cancelled: document or extension changed");
}
static Ref scriptCompleted(Ref ctx,Mutable function,Mutable,size_t count,const Ref arguments[],Ref*){
    try {
        auto binding=functions.find(function);if(binding==functions.end() || count!=2 || JSValueGetType(ctx,arguments[0])!=4 || JSValueGetType(ctx,arguments[1])!=4)return JSValueMakeBoolean(ctx,false);
        const auto id=binding->second->id;const auto frame=binding->second->frame;
        if(!authorized(*binding->second,ctx))return JSValueMakeBoolean(ctx,false);
        auto ticket=valueText(ctx,arguments[0]),result=valueText(ctx,arguments[1]);if(result.size()>1024*1024)return JSValueMakeBoolean(ctx,false);
        std::string key;size_t index=0;for(auto& pair:scriptOperations){if(pair.second.id!=id)continue;for(size_t n=0;n<pair.second.targets.size();n++)if(pair.second.targets[n].ticket==ticket && pair.second.targets[n].frame==frame && pair.second.targets[n].started && !pair.second.targets[n].done){key=pair.first;index=n;break;}if(!key.empty())break;}
        if(key.empty())return JSValueMakeBoolean(ctx,false);
        auto state=frameStates.find(frame);auto operation=scriptOperations.find(key);if(operation==scriptOperations.end() || state==frameStates.end() || state->second.navigationId!=operation->second.targets[index].navigationId){finishOperation(key,"Script document changed");return JSValueMakeBoolean(ctx,false);}
        auto parser=JSGlobalContextCreate(nullptr);auto text=JSStringCreateWithUTF8CString(result.c_str());auto parsed=JSValueMakeFromJSONString(parser,text);JSStringRelease(text);
        std::string error;try{if(!parsed)throw std::runtime_error("Invalid script completion");auto root=object(parser,parsed);auto failure=property(parser,root,"error");if(JSValueGetType(parser,failure)==4)error=valueText(parser,failure);else if(JSValueGetType(parser,property(parser,root,"undefinedMarker"))!=2 && JSValueGetType(parser,property(parser,root,"value"))==0)throw std::runtime_error("Missing script result");}catch(...){JSGlobalContextRelease(parser);throw;}JSGlobalContextRelease(parser);
        if(!error.empty()){finishOperation(key,error.substr(0,1024));return JSValueMakeBoolean(ctx,true);}
        operation=scriptOperations.find(key);if(operation==scriptOperations.end())return JSValueMakeBoolean(ctx,false);
        operation->second.targets[index].result=result;operation->second.targets[index].done=true;
        size_t bytes=0;for(auto& target:operation->second.targets)bytes+=target.result.size();if(bytes>1024*1024){finishOperation(key,"Combined script results exceed 1 MiB");return JSValueMakeBoolean(ctx,true);}
        if(std::all_of(operation->second.targets.begin(),operation->second.targets.end(),[](const ScriptTarget& target){return target.done;}))finishOperation(key);
        return JSValueMakeBoolean(ctx,true);
    }catch(...){return JSValueMakeBoolean(ctx,false);}
}
static bool signalScriptReady(Ref page,Ref frame,const std::string& id,const std::string& navigation,const std::string& documentId,Ref context){
    auto sameGeneration=[&](){auto state=frameStates.find(frame);return state!=frameStates.end() && state->second.page==page && state->second.navigationId==navigation;};
    if(!sameGeneration())return false;
    Document* current=nullptr;for(auto& candidate:documents)if(candidate->page==page && candidate->frame==frame && candidate->id==id && candidate->documentId==documentId && candidate->context==context){current=candidate.get();break;}
    // authorized() can query/create a world and revoke an old binding. Never
    // dereference the candidate after it; recheck the frame generation as well.
    if(!current)return false;const auto request=current->request;
    if(!authorized(*current,context) || !sameGeneration())return false;
    try{privateHostCall(context,request,"runtime.contentReady","null");return true;}catch(...){return false;}
}
static void pumpScripts(Ref page){
    std::vector<std::string> keys;for(auto& pair:scriptOperations)if(pair.second.page==page)keys.push_back(pair.first);
    for(auto& key:keys)for(size_t index=0;;index++){
        auto current=scriptOperations.find(key);if(current==scriptOperations.end() || index>=current->second.targets.size())break;
        auto target=current->second.targets[index];if(target.started)continue;
        const auto id=current->second.id,grant=current->second.grantId,operationId=current->second.operationId;const auto sources=current->second.sources;const auto phase=current->second.phase;const auto about=current->second.matchAboutBlank;
        try {
            auto state=frameStates.find(target.frame);if(state==frameStates.end() || state->second.page!=page || state->second.navigationId!=target.navigationId || !frames.count(target.frame) || frames.at(target.frame)!=target.frameId)throw std::runtime_error("Script target document changed");
            if(state->second.phase<phase)continue;
            auto extension=extensionFor(id);if(!extension || !hostAllowed(*extension,target.frame,effectiveUrl(target.frame,about)))throw std::runtime_error("Script host permission denied");
            current->second.targets[index].started=true;
            installDocument(page,target.frame,extension->world,id,"content","",grant,target.navigationId);
            Document* document=nullptr;for(auto& candidate:documents)if(candidate->page==page && candidate->frame==target.frame && candidate->id==id){document=candidate.get();break;}
            if(!document)throw std::runtime_error("Script world unavailable");
            const auto documentId=document->documentId;ContextLease contextLease(document->context);
            if(!authorized(*document,contextLease.value) || !findDocument(documentId))throw std::runtime_error("Script world unavailable");
            auto context=JSGlobalContextRetain(contextLease.value);current=scriptOperations.find(key);if(current==scriptOperations.end()){JSGlobalContextRelease(context);continue;}current->second.targets[index].documentId=documentId;
            Ref result=nullptr;bool failed=false;
            // Evaluate files independently and in declaration order. A combined
            // string would alter lexical scopes and the last script's result.
            for(const auto& source:sources){
                if(result){JSValueUnprotect(context,result);result=nullptr;}
                if(!signalScriptReady(page,target.frame,id,target.navigationId,documentId,context)){failed=true;break;}
                if(!executionReady(page,target.frame,id,operationId,target.navigationId,documentId) || !scriptOperations.count(key)){failed=true;break;}
                auto text=JSStringCreateWithUTF8CString(source.source.c_str()),url=JSStringCreateWithUTF8CString(source.url.c_str());Ref error=nullptr;result=JSEvaluateScript(context,text,nullptr,url,1,&error);
                failed=error!=nullptr || result==nullptr;if(result)JSValueProtect(context,result);JSStringRelease(text);JSStringRelease(url);if(failed)break;
            }
            // An exception does not roll back listeners installed before it.
            // Copy its status; never read the unrooted exception after calling
            // back into JSC. Root a non-null result before any such call.
            try {
                const bool ready=signalScriptReady(page,target.frame,id,target.navigationId,documentId,context);
                if(failed)throw std::runtime_error("Injected script raised an exception");
                if(!ready)throw std::runtime_error("Script document access changed after execution");
                if(scriptOperations.count(key)){
                    auto resolver=object(context,property(context,JSContextGetGlobalObject(context),"__fluentExtensionResolveScript"));auto ticketText=JSStringCreateWithUTF8CString(target.ticket.c_str());Ref arguments[]={result,JSValueMakeString(context,ticketText)};JSStringRelease(ticketText);Ref completionError=nullptr;JSObjectCallAsFunction(context,resolver,nullptr,2,arguments,&completionError);
                    if(completionError)throw std::runtime_error("Script result completion failed");
                }
            }catch(...){if(result)JSValueUnprotect(context,result);JSGlobalContextRelease(context);throw;}
            if(result)JSValueUnprotect(context,result);JSGlobalContextRelease(context);
        }catch(const std::exception& error){finishOperation(key,error.what());}
    }
    pumpStyles(page);
}
static int integer(Ref ctx,Mutable root,const char* key,int fallback){
    auto value=property(ctx,root,key);if(JSValueGetType(ctx,value)==0 || JSValueGetType(ctx,value)==1)return fallback;Ref error=nullptr;auto number=JSValueToNumber(ctx,value,&error);
    if(error || JSValueGetType(ctx,value)!=3 || !(number>=0 && number<=std::numeric_limits<int>::max()) || number!=static_cast<int>(number))throw std::runtime_error("Invalid injection integer");return static_cast<int>(number);
}
static int frameNumber(Ref page,Ref frame){return WKBundleFrameIsMainFrame(frame)?0:userTabs.at(page).childFrames.at(frame);}
// One operation-bound grant immediately before a native JS/CSS mutation. This
// path does not manufacture a content API endpoint (CSS has no such endpoint).
static bool executionReady(Ref page,Ref frame,const std::string& id,const std::string& operation,const std::string& navigation,const std::string& documentId){
    try{
        if(!WKBundleFramePostContentExtensionSynchronousMessageV1 || !pages.count(page) || !frames.count(frame) || !userTabs.count(page) || registrations.count(page))return false;
        auto current=[&](){auto state=frameStates.find(frame);return state!=frameStates.end() && state->second.page==page && state->second.navigationId==navigation;};
        if(!current())return false;
        auto metadata=nativeCreationJSON(page,frame,false);auto url=frameUrl(frame);
        if(!current())return false;
        const auto& tab=userTabs.at(page);
        auto json="{\"nativeCreation\":"+metadata+",\"id\":"+quote(id)+",\"pageId\":"+quote(pages.at(page))+",\"frameId\":"+quote(frames.at(frame))+",\"documentId\":"+quote(documentId)+",\"role\":\"content\",\"epoch\":\"\",\"url\":"+quote(url)+",\"tabId\":"+std::to_string(tab.tabId)+",\"windowId\":"+std::to_string(tab.windowId)+",\"browserFrameId\":"+std::to_string(frameNumber(page,frame))+",\"navigationId\":"+quote(navigation)+",\"method\":\"extension.executionReady\",\"args\":{\"operationId\":"+quote(operation)+"}}";
        auto name=WKStringCreateWithUTF8CString("FluentExtensions.Request"),body=WKStringCreateWithUTF8CString(json.c_str());Ref reply=nullptr;
        const bool sent=WKBundleFramePostContentExtensionSynchronousMessageV1(frame,name,body,&reply);WKRelease(body);WKRelease(name);
        if(!reply)return false;std::string result;try{result=wkText(reply);}catch(...){WKRelease(reply);throw;}WKRelease(reply);
        if(!sent || !current() || result.size()>65536)return false;
        CreationParser response(result);NativeJSONReadLock lock(response);
        auto allowed=property(response.context,response.root,"ok");return JSValueGetType(response.context,allowed)==2 && JSValueToBoolean(response.context,allowed);
    }catch(...){return false;}
}
// Frames are retained: tracking one can reenter and remove another. The website
// controls this tree, so a large one is cut short, nearest frames first, instead
// of failing the whole injection.
struct FrameTree {std::vector<Ref> values;void add(Ref frame){values.push_back(frame);WKRetain(frame);}FrameTree()=default;~FrameTree(){for(auto frame:values)WKRelease(frame);}FrameTree(const FrameTree&)=delete;FrameTree& operator=(const FrameTree&)=delete;};
static void enumerateFrames(Ref main,FrameTree& result){
    constexpr size_t maximum=1024;if(!main)throw std::runtime_error("Main frame is inaccessible");result.add(main);
    for(size_t index=0;index<result.values.size() && result.values.size()<maximum;index++){
        auto children=WKBundleFrameCopyChildFrames(result.values[index]);if(!children)continue;
        try{const auto count=WKArrayGetSize(children);for(size_t i=0;i<count && result.values.size()<maximum;i++)if(auto child=WKArrayGetItemAtIndex(children,i))result.add(child);}catch(...){WKRelease(children);throw;}WKRelease(children);
    }
}
#include "ExtensionStyles.h"
#include "BrowserAutofill.h"
#include "BrowserFormValues.h"
static bool contextMenusAvailable(){return WKBundleFrameGetJavaScriptWrapperForNodeForWorld && WKBundleFrameCopyExtensionStyleDocumentIdentifierV1 && WKBundlePageSetContextMenuClient && WKBundleHitTestResultCopyNodeHandle && WKBundleNodeHandleCopyDocument && WKBundleNodeHandleCopyOwningDocumentFrame && WKBundleHitTestResultCopyAbsoluteLinkURL && WKBundleHitTestResultCopyAbsoluteImageURL && WKBundleHitTestResultCopyAbsoluteMediaURL && WKBundleHitTestResultCopyLinkLabel && WKBundleHitTestResultGetMediaType && WKBundleHitTestResultGetIsSelected && WKDictionaryCreate;}
static void retireContextMenus(Ref page,Ref frame){
    for(auto item=nativeMenus.begin();item!=nativeMenus.end();)if((!page || item->second.page==page) && (!frame || item->second.frame==frame || item->second.mainFrame==frame))item=nativeMenus.erase(item);else ++item;
}
struct MenuReferences {
    std::vector<Ref> values;
    Ref owned(Ref value){if(value)values.push_back(value);return value;}
    Ref retain(Ref value){return value?owned(WKRetain(value)):nullptr;}
    ~MenuReferences(){for(auto value:values)WKRelease(value);}
};
// Native-only inspection world: no extension/page script is installed here.
// Read the actual clicked node's input type, never value, text, page getters or
// extension JSON. Parent/UA-shadow traversal is bounded and uses captured native
// DOM accessors. No inspected wrapper or helper is published to any guest.
static Ref menuInspectionWorld=nullptr; // one retained world per renderer lifetime
static constexpr const char* menuPasswordInspection=R"MENUINSPECT((()=>{
 'use strict';
 const descriptor=Object.getOwnPropertyDescriptor,apply=Reflect.apply;
 const type=descriptor(HTMLInputElement.prototype,'type').get;
 const parent=descriptor(Node.prototype,'parentNode').get;
 const host=descriptor(ShadowRoot.prototype,'host').get;
 return node=>{
   for(let count=0;node!==null&&count<32;count++){
     try{return apply(type,node,[])==='password';}catch{}
     let next=apply(parent,node,[]);
     if(next===null)try{next=apply(host,node,[]);}catch{}
     node=next;
   }
   return false;
 };
})())MENUINSPECT";
static bool menuNodeIsPassword(Ref frame,Ref node){
    if(!menuInspectionWorld)menuInspectionWorld=WKBundleScriptWorldCreateWorld();
    if(!menuInspectionWorld)throw std::runtime_error("Menu inspection world unavailable");
    auto borrowed=WKBundleFrameGetJavaScriptContextForWorld(frame,menuInspectionWorld);
    if(!borrowed)throw std::runtime_error("Menu inspection context unavailable");
    auto context=JSGlobalContextRetain(borrowed);Ref function=nullptr,wrapper=nullptr;
    try{
        auto source=JSStringCreateWithUTF8CString(menuPasswordInspection);Ref error=nullptr;
        auto evaluated=JSEvaluateScript(context,source,nullptr,nullptr,1,&error);JSStringRelease(source);
        if(error || !evaluated)throw std::runtime_error("Menu inspection helper unavailable");
        function=evaluated;JSValueProtect(context,function);
        // Protect the returned object before any further context API call.
        if(JSValueGetType(context,function)!=5)throw std::runtime_error("Menu inspection helper unavailable");
        // C API creates the real node wrapper in this same private world.
        wrapper=WKBundleFrameGetJavaScriptWrapperForNodeForWorld(frame,node,menuInspectionWorld);
        if(!wrapper)throw std::runtime_error("Menu inspection node unavailable");JSValueProtect(context,wrapper);
        auto result=JSObjectCallAsFunction(context,object(context,function),nullptr,1,&wrapper,&error);
        if(error || !result || JSValueGetType(context,result)!=2)throw std::runtime_error("Menu inspection failed");
        auto password=JSValueToBoolean(context,result);JSValueUnprotect(context,wrapper);wrapper=nullptr;
        JSValueUnprotect(context,function);function=nullptr;JSGlobalContextRelease(context);return password;
    }catch(...){if(wrapper)JSValueUnprotect(context,wrapper);if(function)JSValueUnprotect(context,function);JSGlobalContextRelease(context);throw;}
}
static bool currentMenuSnapshot(const NativeMenuSnapshot& selected){
    auto current=[&](){
        auto user=userTabs.find(selected.page);auto frame=frameStates.find(selected.frame),main=frameStates.find(selected.mainFrame);
        return contextMenusAvailable() && selected.configuration==menuConfiguration && GetTickCount64()-selected.created<=60000 && pages.count(selected.page) && pages.at(selected.page)==selected.pageId
            && user!=userTabs.end() && user->second.tabId==selected.tabId && user->second.windowId==selected.windowId && !registrations.count(selected.page)
            && frame!=frameStates.end() && main!=frameStates.end() && frame->second.page==selected.page && main->second.page==selected.page
            && frame->second.navigationId==selected.navigation && main->second.navigationId==selected.mainNavigation && frame->second.normalContext==selected.context && main->second.normalContext==selected.mainContext
            && nativeIdentityCurrent(selected.page,selected.frame,frame->second.nativeIdentity) && nativeIdentityCurrent(selected.page,selected.mainFrame,main->second.nativeIdentity)
            && frames.count(selected.frame) && frames.at(selected.frame)==selected.frameId && frameNumber(selected.page,selected.frame)==selected.browserFrameId;
    };
    if(!current())return false;
    MenuReferences lease;lease.retain(selected.frame);lease.retain(selected.mainFrame);
    auto context=WKBundleFrameGetJavaScriptContextForWorld(selected.frame,WKBundleScriptWorldNormalWorld());
    if(!current())return false;
    auto mainContext=WKBundleFrameGetJavaScriptContextForWorld(selected.mainFrame,WKBundleScriptWorldNormalWorld());
    if(!current())return false;
    auto document=styleDocument(selected.frame),mainDocument=styleDocument(selected.mainFrame);
    auto frameURL=frameUrl(selected.frame),pageURL=frameUrl(selected.mainFrame);
    return current() && context==selected.context && mainContext==selected.mainContext && document==selected.document && mainDocument==selected.mainDocument && frameURL==selected.frameURL && pageURL==selected.pageURL;
}
static void contextMenuProposed(Ref page,Ref hit,Ref proposed,Ref* replacement,Ref* userData,const void*){
    if(replacement)*replacement=proposed?WKRetain(proposed):nullptr;if(userData)*userData=nullptr;
    // A new ordinary or owned menu invalidates the prior one, even if its
    // Windows dismissal callback was omitted. Original native items survive.
    retireContextMenus();
    try{
        if(!replacement || !userData || !hit || !contextMenusAvailable() || !pages.count(page) || !userTabs.count(page) || registrations.count(page) || !std::any_of(extensions.begin(),extensions.end(),[](const Extension& value){return value.contextMenus;}))return;
        MenuReferences lease;auto node=lease.owned(WKBundleHitTestResultCopyNodeHandle(hit));if(!node)return;
        auto document=lease.owned(WKBundleNodeHandleCopyDocument(node));if(!document)return;
        auto frame=lease.owned(WKBundleNodeHandleCopyOwningDocumentFrame(document));if(!frame || WKBundleFrameGetPage(frame)!=page)return;
        auto mainFrame=lease.retain(WKBundlePageGetMainFrame(page));if(!mainFrame)return;
        // Context getters can initialize globals/reenter retirement. Complete
        // them before freezing identities, then re-find/recheck every map.
        auto clicked=trackFrame(page,frame);auto top=trackFrame(page,mainFrame);
        NativeMenuSnapshot selected{};selected.page=page;selected.frame=frame;selected.mainFrame=mainFrame;selected.context=clicked.normalContext;selected.mainContext=top.normalContext;
        selected.token=token('c');selected.pageId=pages.at(page);selected.frameId=frames.at(frame);selected.navigation=clicked.navigationId;selected.mainNavigation=top.navigationId;
        selected.document=styleDocument(frame);selected.mainDocument=styleDocument(mainFrame);selected.configuration=menuConfiguration;selected.created=GetTickCount64();
        selected.tabId=userTabs.at(page).tabId;selected.windowId=userTabs.at(page).windowId;selected.browserFrameId=frameNumber(page,frame);selected.frameURL=frameUrl(frame);selected.pageURL=frameUrl(mainFrame);
        auto url=[&](Ref value){lease.owned(value);if(!value)return std::string{};auto text=lease.owned(WKURLCopyString(value));return text?wkText(text):std::string{};};
        auto link=url(WKBundleHitTestResultCopyAbsoluteLinkURL(hit)),image=url(WKBundleHitTestResultCopyAbsoluteImageURL(hit)),media=url(WKBundleHitTestResultCopyAbsoluteMediaURL(hit));
        auto label=lease.owned(WKBundleHitTestResultCopyLinkLabel(hit));auto linkText=label?wkText(label):std::string{};
        auto mediaType=WKBundleHitTestResultGetMediaType(hit);std::string kind=mediaType==1?"audio":mediaType==2?"video":!image.empty()?"image":"";
        auto source=mediaType==1 || mediaType==2?media:image;auto selectedText=WKBundleHitTestResultGetIsSelected(hit);auto password=menuNodeIsPassword(frame,node);
        for(auto& text:{selected.frameURL,selected.pageURL,link,image,media})if(text.size()>8192 || text.find('\0')!=std::string::npos)throw std::runtime_error("Menu URL exceeds its captured limit");
        if(linkText.size()>4096 || !currentMenuSnapshot(selected))throw std::runtime_error("Menu document changed during capture");
        selected.json="{\"token\":"+quote(selected.token)+",\"pageId\":"+quote(selected.pageId)+",\"frameId\":"+quote(selected.frameId)+",\"navigationId\":"+quote(selected.navigation)+",\"nativeDocumentId\":"+quote(selected.document)+",\"tabId\":"+std::to_string(selected.tabId)+",\"windowId\":"+std::to_string(selected.windowId)+",\"browserFrameId\":"+std::to_string(selected.browserFrameId)+",\"frameUrl\":"+quote(selected.frameURL)+",\"pageUrl\":"+quote(selected.pageURL)+",\"linkUrl\":"+quote(link)+",\"linkText\":"+quote(linkText)+",\"srcUrl\":"+quote(source)+",\"mediaType\":"+quote(kind)+",\"isSelected\":"+(selectedText?"true":"false")+",\"password\":"+(password?"true":"false")+"}";
        if(selected.json.size()>65536)throw std::runtime_error("Menu snapshot exceeds quota");
        auto snapshot=lease.owned(WKStringCreateWithUTF8CString(selected.json.c_str()));auto key=lease.owned(WKStringCreateWithUTF8CString("fluentContextMenuV1"));auto frameKey=lease.owned(WKStringCreateWithUTF8CString("frame"));
        Ref keys[]={key,frameKey},values[]={snapshot,frame};auto metadata=lease.owned(WKDictionaryCreate(keys,values,2));if(!metadata)throw std::runtime_error("Menu metadata unavailable");
        nativeMenus.emplace(selected.token,std::move(selected));*userData=WKRetain(metadata);
    }catch(...){retireContextMenus();status("Extension menu snapshot unavailable; native built-ins retained");}
}
static void contextMenuMessage(Ref page,const std::string& name,Ref data){
    auto parser=JSGlobalContextCreate(nullptr);std::string request,menu;
    try{
        auto json=wkText(data);if(json.size()>4096)throw std::runtime_error("Menu command exceeds quota");auto text=JSStringCreateWithUTF8CString(json.c_str());auto parsed=JSValueMakeFromJSONString(parser,text);JSStringRelease(text);if(!parsed)throw std::runtime_error("Invalid menu command");
        auto root=object(parser,parsed);menu=optionalText(parser,root,"menuToken");if(menu.empty() || menu.size()>128)throw std::runtime_error("Invalid menu token");
        auto found=nativeMenus.find(menu);
        if(name=="FluentExtensions.CancelContextMenu"){if(found!=nativeMenus.end() && found->second.page==page)nativeMenus.erase(found);JSGlobalContextRelease(parser);return;}
        request=optionalText(parser,root,"requestId");auto id=optionalText(parser,root,"id");if(request.empty() || request.size()>128 || id.empty() || id.size()>128)throw std::runtime_error("Invalid menu request");
        if(found==nativeMenus.end() || found->second.page!=page)throw std::runtime_error("Menu token is no longer current");
        auto selected=found->second;nativeMenus.erase(found); // single use, including refused selections
        auto extension=extensionFor(id);if(!extension || !extension->contextMenus || !currentMenuSnapshot(selected))throw std::runtime_error("Menu document or package changed");
        postJson("FluentExtensions.ContextMenuResult","{\"requestId\":"+quote(request)+",\"menuToken\":"+quote(menu)+",\"accepted\":true,\"context\":"+selected.json+"}");
    }catch(...){if(!request.empty())postJson("FluentExtensions.ContextMenuResult","{\"requestId\":"+quote(request)+",\"menuToken\":"+quote(menu)+",\"accepted\":false}");}
    JSGlobalContextRelease(parser);
}
static void injectionMessage(Ref page,const std::string& name,Ref data){
    auto parser=JSGlobalContextCreate(nullptr);std::string id,operation;std::string responseName=name=="FluentExtensions.InspectFrames"?"FluentExtensions.FrameSnapshot":"FluentExtensions.ScriptResult";
    try {
        auto json=wkText(data);if(json.size()>2*1024*1024)throw std::runtime_error("Injection command exceeds quota");auto text=JSStringCreateWithUTF8CString(json.c_str());auto parsed=JSValueMakeFromJSONString(parser,text);JSStringRelease(text);if(!parsed)throw std::runtime_error("Invalid injection command");
        auto root=object(parser,parsed);id=valueText(parser,property(parser,root,"id"));operation=valueText(parser,property(parser,root,"operationId"));
        if(id.empty() || operation.empty() || id.size()>128 || operation.size()>128)throw std::runtime_error("Invalid injection identity");
        auto key=operationKey(id,operation);
        if(name=="FluentExtensions.CancelScript"){cancelStyleOperation(page,key);if(scriptOperations.count(key) && scriptOperations.at(key).page==page)finishOperation(key,"Script execution cancelled");JSGlobalContextRelease(parser);return;}
        auto extension=extensionFor(id);if(!extension || !extension->dynamicScripts || !userTabs.count(page) || registrations.count(page))throw std::runtime_error("Dynamic injection requires an enabled extension and registered user tab");
        if(name=="FluentExtensions.InspectFrames"){
            auto selection=object(parser,property(parser,root,"selection"));auto frameId=integer(parser,selection,"frameId",0);auto all=JSValueToBoolean(parser,property(parser,selection,"allFrames")),about=JSValueToBoolean(parser,property(parser,selection,"matchAboutBlank"));
            auto selectedFrameType=JSValueGetType(parser,property(parser,selection,"frameId"));auto idsValue=property(parser,selection,"frameIds");const auto hasIds=JSValueGetType(parser,idsValue)!=0 && JSValueGetType(parser,idsValue)!=1;
            if(((all || hasIds) && selectedFrameType!=0 && selectedFrameType!=1) || (all && hasIds))throw std::runtime_error("Combined injection frame selectors are invalid");
            std::unordered_set<int> selectedIds;if(hasIds){auto list=object(parser,idsValue);auto idsCount=length(parser,list,64);if(!idsCount)throw std::runtime_error("No requested frame IDs");for(unsigned i=0;i<idsCount;i++){auto value=JSObjectGetPropertyAtIndex(parser,list,i,nullptr);Ref error=nullptr;auto number=JSValueToNumber(parser,value,&error);if(error || JSValueGetType(parser,value)!=3 || !(number>=0 && number<=std::numeric_limits<int>::max()) || number!=static_cast<int>(number) || !selectedIds.insert(static_cast<int>(number)).second)throw std::runtime_error("Invalid or duplicate injection frame ID");}}else if(!all)selectedIds.insert(frameId);
            // Named frames are looked up directly, whatever the size of the tree.
            FrameTree tree;auto main=WKBundlePageGetMainFrame(page);if(!main)throw std::runtime_error("Main frame is inaccessible");
            if(all)enumerateFrames(main,tree);else for(auto selectedId:selectedIds){
                Ref frame=selectedId==0?main:nullptr;if(!frame)for(const auto& child:userTabs.at(page).childFrames)if(child.second==selectedId){frame=child.first;break;}
                if(!frame || WKBundleFrameGetPage(frame)!=page)throw std::runtime_error("No matching accessible injection frame");tree.add(frame);
            }
            std::string framesJson="[";size_t selected=0,skipped=0;
            for(auto frame:tree.values)try{
                if(selected>=64 || WKBundleFrameGetPage(frame)!=page){++skipped;continue;}
                identifyFrame(page,frame);auto number=frameNumber(page,frame);if(!all && !selectedIds.count(number))continue;const auto state=trackFrame(page,frame);auto url=frameUrl(frame);if(!about && (url=="about:blank" || url=="about:srcdoc") && all)continue;
                auto effective=effectiveUrl(frame,about);
                // Snapshot actual native identifiers alongside adapter handles.
                // The UI channel reauthenticates these at execution, after any
                // queued permission change or document replacement.
                std::string nativeFrame,nativeDocument,nativeGeneration;
                {CreationParser identity(nativeCreationJSON(page,frame,false));NativeJSONReadLock lock(identity);
                    nativeFrame=optionalText(identity.context,identity.root,"targetFrameId");nativeDocument=optionalText(identity.context,identity.root,"targetDocumentId");nativeGeneration=optionalText(identity.context,identity.root,"targetGeneration");}
                if(nativeFrame.empty() || nativeDocument.empty() || nativeGeneration.empty())throw std::runtime_error("No current native injection document");
                auto parent=WKBundleFrameGetParentFrame(frame);std::string entry="{\"frameId\":"+quote(frames.at(frame))+",\"navigationId\":"+quote(state.navigationId)+",\"nativeFrameId\":"+quote(nativeFrame)+",\"nativeDocumentId\":"+quote(nativeDocument)+",\"nativeGeneration\":"+quote(nativeGeneration)+",\"browserFrameId\":"+std::to_string(number)+",\"url\":"+quote(url)+",\"effectiveUrl\":"+quote(effective)+",\"phase\":"+quote(state.phase==0?"document_start":state.phase==1?"document_end":"document_idle")+",\"isMainFrame\":"+(number==0?"true":"false");
                if(parent && frames.count(parent))entry+=",\"parentFrameId\":"+quote(frames.at(parent));entry+="}";
                ++selected;if(framesJson.size()>1)framesJson+=",";framesJson+=entry;
            }catch(...){if(!all || WKBundleFrameIsMainFrame(frame))throw;++skipped;}
            if(skipped)status("Extension injection skipped "+std::to_string(skipped)+" frame(s)");
            if(!selected || (!all && selected!=selectedIds.size()))throw std::runtime_error("No matching accessible injection frame or incomplete selection");framesJson+="]";
            postJson(responseName.c_str(),"{\"operationId\":"+quote(operation)+",\"id\":"+quote(id)+",\"pageId\":"+quote(pages.at(page))+",\"complete\":true,\"frames\":"+framesJson+"}");JSGlobalContextRelease(parser);return;
        }
        if(scriptOperations.size()+styleOperationCount()>=128 || scriptOperations.count(key))throw std::runtime_error("Too many or duplicate script operations");
        ScriptOperation pending{};pending.page=page;pending.id=id;pending.operationId=operation;pending.grantId=valueText(parser,property(parser,root,"grantId"));pending.matchAboutBlank=JSValueToBoolean(parser,property(parser,root,"matchAboutBlank"));
        auto runAt=valueText(parser,property(parser,root,"runAt"));if(runAt!="document_start" && runAt!="document_end" && runAt!="document_idle")throw std::runtime_error("Invalid injection phase");pending.phase=runAt=="document_start"?0:runAt=="document_end"?1:2;
        if(pending.grantId.empty() || pending.grantId.size()>128)throw std::runtime_error("Invalid script grant quota");
        auto sources=object(parser,property(parser,root,"sources"));auto sourceCount=length(parser,sources,32);if(!sourceCount)throw std::runtime_error("No injection sources");size_t sourceBytes=0;
        for(unsigned i=0;i<sourceCount;i++){auto item=object(parser,JSObjectGetPropertyAtIndex(parser,sources,i,nullptr));ScriptSource source{valueText(parser,property(parser,item,"source")),valueText(parser,property(parser,item,"sourceUrl"))};sourceBytes+=source.source.size();if(sourceBytes>1024*1024 || source.url.size()>2048 || source.source.find('\0')!=std::string::npos || source.url.find('\0')!=std::string::npos)throw std::runtime_error("Invalid script source quota");pending.sources.push_back(std::move(source));}
        auto targets=object(parser,property(parser,root,"targets"));auto count=length(parser,targets,64);if(!count)throw std::runtime_error("No script targets");
        for(unsigned i=0;i<count;i++){
            auto target=object(parser,JSObjectGetPropertyAtIndex(parser,targets,i,nullptr));auto frameId=valueText(parser,property(parser,target,"frameId")),navigation=valueText(parser,property(parser,target,"navigationId"));auto number=integer(parser,target,"browserFrameId",-1);
            Ref frame=nullptr;for(auto& pair:frames)if(pair.second==frameId){frame=pair.first;break;}
            auto state=frameStates.find(frame);if(!frame || state==frameStates.end() || state->second.page!=page || state->second.navigationId!=navigation || frameNumber(page,frame)!=number || !hostAllowed(*extension,frame,effectiveUrl(frame,pending.matchAboutBlank)))throw std::runtime_error("Injection target changed or lacks host permission");
            if(std::any_of(pending.targets.begin(),pending.targets.end(),[&](const ScriptTarget& prior){return prior.frame==frame;}))throw std::runtime_error("Duplicate script frame");
            pending.targets.push_back({frame,frameId,navigation,token('x'),number,false,false,"",""});
        }
        scriptOperations.emplace(key,std::move(pending));JSGlobalContextRelease(parser);pumpScripts(page);
    }catch(const std::exception& error){
        JSGlobalContextRelease(parser);postJson(responseName.c_str(),"{\"operationId\":"+quote(operation)+",\"id\":"+quote(id)+",\"pageId\":"+quote(pages.count(page)?pages.at(page):"")+",\"complete\":false,\"frames\":[],\"results\":[],\"error\":"+quote(error.what())+"}");
    }
}
static void cleared(Ref page,Ref frame,Ref world,const void*) {
    FrameLease frameLease(frame);
    try {
        if(!registrations.count(page) && !bootstrapCreationPage(page))return;
        auto url=frameUrl(frame);
        auto currentContext=WKBundleFrameGetJavaScriptContextForWorld(frame,world);
        bool replaced=false;for(auto& doc:documents)if(doc->page==page && doc->frame==frame && doc->world==world && !doc->cachedWindow && doc->context!=currentContext){replaced=true;break;}
        if(replaced){cancelScripts(page,frame);revokeDocuments(page,frame,nullptr,world,true);}
        if(world==WKBundleScriptWorldNormalWorld()) {
            // An actual clear retires the generation even if JSC reuses a
            // context address. Ordinary inspection/provisional UI requests do not.
            revokeMainScriptRunners(page,frame);
            if(userTabs.count(page))trackFrame(page,frame,true);
            auto registered=registrations.find(page);
            // Only exact private package URLs receive normal-world APIs. A
            // public resource, about:blank, external or foreign-owner child
            // never passes this prefix plus native excluded-page identity.
            if(registered!=registrations.end() && url.rfind(registered->second.urlPrefix,0)==0 && extensionFor(registered->second.id)){const auto record=registered->second;installDocument(page,frame,world,record.id,record.role,record.epoch);}
        } else if(!registrations.count(page))for(auto& extension:extensions)if(extension.world==world) {
            // An actual clear always retires bare bindings, even when a reload
            // reuses both the URL and JSC context address. Only matching isolated
            // blocks create a privileged content Document/endpoint.
            revokeMainScriptRunners(page,frame,nullptr,world);
            const auto id=extension.id;
            auto script=std::find_if(extension.scripts.begin(),extension.scripts.end(),[&](const Script& script){return script.world=="ISOLATED" && matchesFrame(script,frame,extension);});
            if(script!=extension.scripts.end()){const auto registration=script->registrationId;const auto about=script->matchAboutBlank;installDocument(page,frame,world,id,"content","","","",registration,about);}
            auto current=extensionFor(id);
            if(current && current->world==world && std::any_of(current->scripts.begin(),current->scripts.end(),[&](const Script& script){return script.world=="MAIN" && matchesFrame(script,frame,*current);}))installMainScriptRunner(page,frame,world,id);
            break;
        }
    }catch(...){status("Content-script injection failed; no main-world fallback");}
}
static void appendPreparedScripts(Mutable descriptor) {
    size_t preparedCount=0;
    for(auto& extension:extensions)for(size_t index=0;index<extension.scripts.size();index++) {
        auto& script=extension.scripts[index];if(!script.registrationId.empty())continue;const auto runner=script.world=="MAIN"?"__fluentExtensionRunMainScript":"__fluentExtensionRunScript";std::string code="if(typeof "+std::string(runner)+"==='function')"+runner+"("+quote(script.key)+")";
        if(script.runAt=="document_idle")code="setTimeout(()=>{"+code+";},0)";
        auto source=WKStringCreateWithUTF8CString(code.c_str());auto accepted=WKExtensionPagePreparationAddUserScriptV1(descriptor,source,extension.world,script.runAt=="document_start" ? 0U : 1U,script.allFrames ? 0U : 1U);WKRelease(source);if(!accepted)throw std::runtime_error("Initial static script preparation rejected");++preparedCount;
    }
    // These fixed phase triggers are prepared even before the first dynamic
    // registration. Future navigations query browser-updated native definitions
    // rather than a stale per-page snapshot or a retired creator package plan.
    for(auto& extension:extensions)if(extension.registeredScripts)for(const auto* phase:{"document_start","document_end","document_idle"}){
        std::string code="if(typeof __fluentExtensionRunRegisteredScripts==='function')__fluentExtensionRunRegisteredScripts("+quote(phase)+")";
        if(std::string(phase)=="document_idle")code="setTimeout(()=>{"+code+";},0)";
        auto source=WKStringCreateWithUTF8CString(code.c_str());auto accepted=WKExtensionPagePreparationAddUserScriptV1(descriptor,source,extension.world,std::string(phase)=="document_start"?0U:1U,0U);WKRelease(source);if(!accepted)throw std::runtime_error("Registered phase trigger preparation rejected");++preparedCount;
    }
    // Registered last, so this zero-delay task runs after the already queued
    // document_idle wrappers and their synchronous listener initialization.
    // It does not wait for arbitrary Promise/network work inside an extension.
    for(auto& extension:extensions)if(std::any_of(extension.scripts.begin(),extension.scripts.end(),[](const Script& script){return script.world=="ISOLATED";})) {
        auto source=WKStringCreateWithUTF8CString("setTimeout(()=>{if(typeof __fluentExtensionRequest==='function')__fluentExtensionRequest('runtime.contentReady','null');},0)");
        auto accepted=WKExtensionPagePreparationAddUserScriptV1(descriptor,source,extension.world,1U,0U);WKRelease(source);if(!accepted)throw std::runtime_error("Initial content-ready preparation rejected");++preparedCount;
    }
    if(!preparedCount){auto source=WKStringCreateWithUTF8CString("void 0");auto accepted=WKExtensionPagePreparationAddUserScriptV1(descriptor,source,WKBundleScriptWorldNormalWorld(),0U,0U);WKRelease(source);if(!accepted)throw std::runtime_error("Empty-plan native marker rejected");}
}
static void finished(Ref,Ref,Ref*,const void*);
static void loaded(Ref,Ref,Ref*,const void*);
static void removed(Ref,Ref,Ref*,const void*);
static void willInjectCreation(Ref page,Ref frame,Ref world,const void*){
    FrameLease frameLease(frame);if(!injectingCreationFrames.insert(frame).second)return;
    struct Guard{Ref frame;~Guard(){injectingCreationFrames.erase(frame);}} guard{frame};
    bool bound=false;
    try{
        if(!bootstrapCreationPage(page))return;bound=true;auto identity=nativeIdentity(page,frame);trackFrame(page,frame);
        if(world==WKBundleScriptWorldNormalWorld())return;
        for(auto& extension:extensions)if(extension.world==world){
            // Installation can reenter configuration. Copy, then look up again.
            const auto id=extension.id;
            auto script=std::find_if(extension.scripts.begin(),extension.scripts.end(),[&](const Script& candidate){return candidate.world=="ISOLATED" && matchesFrame(candidate,frame,extension);});
            if(script!=extension.scripts.end()){const auto registration=script->registrationId;const auto about=script->matchAboutBlank;installDocument(page,frame,world,id,"content","","","",registration,about);}
            auto current=extensionFor(id);
            if(current && current->world==world && std::any_of(current->scripts.begin(),current->scripts.end(),[&](const Script& candidate){return candidate.world=="MAIN" && matchesFrame(candidate,frame,*current);}))installMainScriptRunner(page,frame,world,id);
            if(!nativeIdentityCurrent(page,frame,identity))throw std::runtime_error("Initial document changed during bootstrap");break;
        }
    }catch(...){
        // The website chooses frame URLs and counts, so a failure in one frame
        // must not end the page's binding. Deny this frame only, as long as the
        // page binding itself still has the current owner and generation.
        if(bound)try{if(bootstrapCreationPage(page)){revokeDocuments(page,frame,nullptr,world,true);status("Extension scripts denied for one frame");return;}}catch(...){}
        WKBundlePageRetireExtensionCreationBindingV1(page);nativePageBindings.erase(page);status("Initial native extension bootstrap denied; page recreation required");
    }
}
static bool prepareCreation(Mutable descriptor,uint64_t nativePageID,uint64_t tabID,uint64_t windowID,uint64_t ownerGeneration,uint64_t configurationGeneration,Ref owner,Ref plan,const void*){
    (void)nativePageID;
    try{
        if(configuredPlan.empty())configure(plan);
        if(wkText(plan)!=configuredPlan || wkText(owner)!=configuredOwner || std::to_string(ownerGeneration)!=configuredOwnerGeneration || std::to_string(configurationGeneration)!=configuredGeneration || !tabID || windowID!=1)return false;
        CreationLoaderV9 client{};client.base.version=9;client.callbacks[4]=reinterpret_cast<void*>(finished);client.callbacks[5]=reinterpret_cast<void*>(loaded);client.callbacks[11]=reinterpret_cast<void*>(removed);client.callbacks[14]=reinterpret_cast<void*>(cleared);client.callbacks[23]=reinterpret_cast<void*>(windowDisconnected);client.callbacks[24]=reinterpret_cast<void*>(windowReconnected);client.callbacks[25]=reinterpret_cast<void*>(windowDestroyed);client.callbacks[36]=reinterpret_cast<void*>(willInjectCreation);
        if(!WKExtensionPagePreparationSetLoaderClientV1(descriptor,&client))return false;appendPreparedScripts(descriptor);return true;
    }catch(...){status("Complete initial script plan rejected");return false;}
}
static void finished(Ref page,Ref frame,Ref*,const void*) {
    FrameLease frameLease(frame);
    try {
        const auto mainFrame=WKBundleFrameIsMainFrame(frame);
        if(userTabs.count(page)){auto& state=trackFrame(page,frame);state.phase=std::max(state.phase,1);pumpScripts(page);}if(!mainFrame)return;
        // A call can run script that removes documents. Copy the IDs first.
        std::vector<std::string> owned;for(const auto& doc:documents)if(doc->page==page && doc->frame==frame && doc->role!="content")owned.push_back(doc->documentId);
        for(const auto& documentId:owned)if(auto doc=findDocument(documentId)){ContextLease lease(doc->context);const auto request=doc->request;privateHostCall(lease.value,request,"runtime.ready","null");}
    }catch(...){status("Owned extension-page readiness notification failed");}
}
static void loaded(Ref page,Ref frame,Ref*,const void*) {FrameLease frameLease(frame);try{if(userTabs.count(page)){trackFrame(page,frame).phase=2;pumpScripts(page);}}catch(...){status("Dynamic injection phase update failed");}}
static void removed(Ref page,Ref frame,Ref*,const void*) {FrameLease frameLease(frame);if(auto state=frameStates.find(frame);state!=frameStates.end())retireFrame(state->second);cancelScripts(page,frame);revokeDocuments(page,frame);frameStates.erase(frame);framePages.erase(frame);frames.erase(frame);if(auto tab=userTabs.find(page);tab!=userTabs.end())tab->second.childFrames.erase(frame);}
static void created(Ref,Ref page,const void*) {
    try{
    if(!pages.count(page))pages[page]=token('p');const auto ordinaryPrepared=bootstrapCreationPage(page);WindowLoaderV1 client{};client.base.version=1;client.callbacks[4]=reinterpret_cast<void*>(finished);client.callbacks[5]=reinterpret_cast<void*>(loaded);client.callbacks[11]=reinterpret_cast<void*>(removed);client.callbacks[14]=reinterpret_cast<void*>(cleared);client.callbacks[23]=reinterpret_cast<void*>(windowDisconnected);client.callbacks[24]=reinterpret_cast<void*>(windowReconnected);client.callbacks[25]=reinterpret_cast<void*>(windowDestroyed);if(!ordinaryPrepared)WKBundlePageSetPageLoaderClient(page,&client.base);
    if(contextMenusAvailable()){MenuClient menu{};menu.base.version=0;menu.proposed=contextMenuProposed;WKBundlePageSetContextMenuClient(page,&menu.base);}
    }catch(...){WKBundlePageRetireExtensionCreationBindingV1(page);nativePageBindings.erase(page);status("Native creation callback rejected; page remains unbound");}
}
static void destroyed(Ref,Ref page,const void*) {requestPageDestroyed(page);activeTabGrants.erase(page);nativePageBindings.erase(page);retireContextMenus(page);cancelAutofill(page);cancelFormValues(page);for(auto& pair:frameStates)if(pair.second.page==page)retireFrame(pair.second);cancelScripts(page);std::vector<Ref> removedFrames;for(auto& pair:framePages)if(pair.second==page)removedFrames.push_back(pair.first);for(auto& doc:documents)if(doc->page==page)removedFrames.push_back(doc->frame);revokeDocuments(page);for(auto frame:removedFrames){frames.erase(frame);frameStates.erase(frame);framePages.erase(frame);}registrations.erase(page);userTabs.erase(page);pages.erase(page);}
static std::string optionalText(Ref ctx,Mutable source,const char* key){auto value=property(ctx,source,key);return JSValueGetType(ctx,value)==4 ? valueText(ctx,value) : "";}
// Metadata-only native proof; no JS invocation can mint a host probe reply.
static std::string backgroundFetchAuthority(Document& doc) {
    CreationParser metadata(nativeCreationJSON(doc.page,doc.frame,true));
    std::string key;for(auto name:{"owner","ownerGeneration","configurationGeneration","nativePageProxyId","targetPageId","targetFrameId","targetDocumentId","targetDocumentProcessId","targetGeneration"}){if(!key.empty())key+="/";key+=optionalText(metadata.context,metadata.root,name);}
    return key+"/1";
}
static void event(Ref data,Ref targetPage=nullptr) {
    auto json=wkText(data);NativeParserGroupScope parserGroup;auto parser=createNativeParserContext();auto text=JSStringCreateWithUTF8CString(json.c_str());auto value=JSValueMakeFromJSONString(parser,text);JSStringRelease(text);
    try {
        NativeParserValueRoot parsedRoot(parser,value);
        auto root=object(parser,value);auto target=object(parser,property(parser,root,"target"));auto id=optionalText(parser,target,"id"),page=optionalText(parser,target,"pageId"),frame=optionalText(parser,target,"frameId"),document=optionalText(parser,target,"documentId");
        if(id.empty())throw std::runtime_error("Untargeted extension event");
        const auto messageType=optionalText(parser,root,"type");
        if(messageType=="background.fetch.probe") {
            auto probeId=optionalText(parser,root,"probeId"),expected=optionalText(parser,root,"nativeAuthorityKey");
            if(probeId.size()!=32 || expected.empty() || expected.size()>1024 || page.empty() || frame.empty() || document.empty())throw std::runtime_error("Invalid background fetch probe");
            bool addressed=false,current=false;for(auto& candidate:documents)if((!targetPage || candidate->page==targetPage) && candidate->id==id && candidate->pageId==page && candidate->frameId==frame) {
                addressed=true;
                // authorized may retire/reallocate Document records. Copy the
                // token and re-find before reading fields after that call.
                const auto selectedId=candidate->documentId;
                if(candidate->documentId==document && candidate->role=="background" && candidate->mainFrame && authorized(*candidate,candidate->context)) {
                    for(auto& live:documents)if(live->documentId==selectedId && live->role=="background") {current=backgroundFetchAuthority(*live)==expected;break;}
                }
                break;
            }
            // This context message is broadcast to renderer processes. A
            // non-owner must not race the real owner's proof with a false ack.
            // An owning page/frame with a stale Document explicitly denies.
            if(addressed)postJson("FluentExtensions.BackgroundFetchProbe","{\"probeId\":"+quote(probeId)+",\"documentId\":"+quote(document)+",\"nativeAuthorityKey\":"+quote(expected)+",\"current\":"+(current?"true":"false")+"}");
            JSGlobalContextRelease(parser);return;
        }
        // The callback may synchronously respond, so snapshot stable IDs before
        // dispatch and re-find after each callback rather than iterating a live
        // native vector across reentrant script execution.
        std::vector<std::string> selected;for(auto& doc:documents)if((!targetPage || doc->page==targetPage) && doc->id==id && (page.empty() || doc->pageId==page) && (frame.empty() || doc->frameId==frame) && (document.empty() || doc->documentId==document))selected.push_back(doc->documentId);
        for(auto& selectedId:selected) {
            auto doc=findDocument(selectedId);if(!doc)continue;ContextLease lease(doc->context);const auto context=lease.value;
            const auto fetchResult=messageType=="background.fetch.result" || messageType.rfind("background.xhr.",0)==0;
            if(fetchResult && (doc->role!="background" || !doc->mainFrame || backgroundFetchAuthority(*doc)!=optionalText(parser,root,"nativeAuthorityKey")))continue;
            if(!authorized(*doc,context))continue;
            doc=findDocument(selectedId);if(!doc || doc->context!=context || !doc->deliver)continue;const auto deliver=doc->deliver;
            // From here on use only the retained context, never the record.
            auto source=JSStringCreateWithUTF8CString(json.c_str());auto argument=JSValueMakeFromJSONString(context,source);JSStringRelease(source);if(!argument)continue;
            Ref error=nullptr;JSObjectCallAsFunction(context,deliver,nullptr,1,&argument,&error);
        }
        JSGlobalContextRelease(parser);
    }catch(...){JSGlobalContextRelease(parser);throw;}
}
// Only the browser's injected-bundle channel reaches this command. Keeping
// optional hosts separate lets a consent change update existing documents
// without changing their package/creation epoch or granting a JS setter.
static void updateOptionalHosts(Ref data,bool initial=false){
    auto parser=JSGlobalContextCreate(nullptr);try{
        auto json=wkText(data);if(json.size()>1024*1024)throw std::runtime_error("Optional host command exceeds quota");auto text=JSStringCreateWithUTF8CString(json.c_str());auto parsed=JSValueMakeFromJSONString(parser,text);JSStringRelease(text);if(!parsed)throw std::runtime_error("Invalid optional host command");
        auto root=object(parser,parsed);if(!initial)requireCurrentCreationOwner(parser,root);auto id=valueText(parser,property(parser,root,"id"));if(id.size()!=32 || !std::all_of(id.begin(),id.end(),[](unsigned char value){return std::isxdigit(value)!=0;}))throw std::runtime_error("Invalid optional host owner");
        // Leave out an unusable pattern, which grants nothing, instead of failing
        // the command: that would also drop the removal of other hosts.
        auto usable=[](const std::string& pattern){
            // The browser's limit counts UTF-16 units, not UTF-8 bytes.
            const auto characters=wide(pattern).size();if(!characters || characters>2048 || std::any_of(pattern.begin(),pattern.end(),[](unsigned char value){return value<32 || value==127;}))return false;
            auto split=pattern.find("://");if(split==std::string::npos || (pattern.substr(0,split)!="http" && pattern.substr(0,split)!="https" && pattern.substr(0,split)!="*"))return false;
            const auto rest=pattern.substr(split+3);const auto slash=rest.find('/');if(slash==std::string::npos || slash==0)return false;const auto host=rest.substr(0,slash);
            if(host.front()=='[')return host.size()>2 && host.back()==']' && host.find(':')!=std::string::npos && host.substr(1,host.size()-2).find_first_not_of("0123456789abcdefABCDEF:.")==std::string::npos;
            return host.find_first_of("@?# \\:")==std::string::npos;
        };
        auto hosts=strings(parser,root,"hosts");if(std::erase_if(hosts,[&](const std::string& pattern){return !usable(pattern);}))status("Unusable optional host pattern ignored");
        if(auto extension=extensionFor(id)){
            const auto removed=std::any_of(extension->optionalHostMatches.begin(),extension->optionalHostMatches.end(),[&](const std::string& old){return std::find(hosts.begin(),hosts.end(),old)==hosts.end();});extension->optionalHostMatches=std::move(hosts);
            if(removed){std::vector<Ref> affected;for(const auto& page:pages)affected.push_back(page.first);for(auto page:affected)cancelScripts(page,nullptr,&id);}
        }
        JSGlobalContextRelease(parser);
    }catch(...){JSGlobalContextRelease(parser);throw;}
}
static void updateRegisteredScripts(Ref data,bool initial=false){
    auto parser=JSGlobalContextCreate(nullptr);try{
        auto json=wkText(data);if(json.size()>16*1024*1024)throw std::runtime_error("Registered script command exceeds quota");auto text=JSStringCreateWithUTF8CString(json.c_str());auto parsed=JSValueMakeFromJSONString(parser,text);JSStringRelease(text);if(!parsed)throw std::runtime_error("Invalid registered script command");
        auto root=object(parser,parsed);if(!initial)requireCurrentCreationOwner(parser,root);auto id=valueText(parser,property(parser,root,"id"));auto extension=extensionFor(id);if(!extension || !extension->registeredScripts){JSGlobalContextRelease(parser);return;}
        auto scripts=object(parser,property(parser,root,"scripts"));auto count=length(parser,scripts,64);std::vector<Script> next;std::unordered_set<std::string> keys;size_t bytes=0;
        for(const auto& script:extension->scripts)if(script.registrationId.empty()){next.push_back(script);keys.insert(script.key);}
        if(next.size()+count>64)throw std::runtime_error("Registered script count exceeds package quota");
        for(unsigned index=0;index<count;index++){
            auto entry=object(parser,JSObjectGetPropertyAtIndex(parser,scripts,index,nullptr));
            Script script{strings(parser,entry,"matches"),strings(parser,entry,"js"),strings(parser,entry,"css"),strings(parser,entry,"excludeMatches"),strings(parser,entry,"includeGlobs"),strings(parser,entry,"excludeGlobs"),valueText(parser,property(parser,entry,"runAt")),JSValueToBoolean(parser,property(parser,entry,"allFrames")),optionalText(parser,entry,"key"),optionalText(parser,entry,"registrationId"),JSValueToBoolean(parser,property(parser,entry,"matchAboutBlank"))};
            const auto world=optionalText(parser,entry,"world");if(!world.empty())script.world=world;
            if(script.world!="ISOLATED" || script.key.empty() || script.key.size()>128 || !keys.insert(script.key).second || script.registrationId.empty() || script.registrationId.size()>64 || script.matches.empty() || (script.runAt!="document_start" && script.runAt!="document_end" && script.runAt!="document_idle"))throw std::runtime_error("Invalid registered script definition");
            for(const auto& source:script.js)bytes+=source.size();for(const auto& source:script.css)bytes+=source.size();if(bytes>8*1024*1024)throw std::runtime_error("Registered script sources exceed quota");next.push_back(std::move(script));
        }
        // Existing documents/ports and their native creator leases survive.
        // Delayed phase triggers look up current stable keys before execution.
        extension->scripts=std::move(next);JSGlobalContextRelease(parser);
    }catch(...){JSGlobalContextRelease(parser);throw;}
}
static void received(Ref,Ref name,Ref data,const void*) {
    try {auto message=wkText(name);if(requestContextMessage(message,data))return;if(message=="FluentExtensions.Configure")configure(data);else if(message=="FluentExtensions.Event")event(data);else if(message=="FluentExtensions.UpdateOptionalHosts")updateOptionalHosts(data);else if(message=="FluentExtensions.UpdateRegisteredScripts")updateRegisteredScripts(data);}catch(...){status("Extension configuration/event rejected");}
}
static void initializeConfiguration(Ref data){
    // Mutable permission/registration snapshots never alter the exact engine
    // creator-plan bytes. A fresh renderer applies them before page creation,
    // while existing renderers receive the same updates on the browser channel.
    CreationParser parser(wkText(data));
    if(optionalText(parser.context,parser.root,"kind")!="fluent-extension-state-v1"){configure(data);return;}
    // Applied on every exit. If the plan below fails, requests are still held
    // for the listeners and denied, never loaded unfiltered.
    auto interested=property(parser.context,parser.root,"requestInterests");
    struct Interests{bool enabled;~Interests(){try{setRequestInterests(enabled);}catch(...){}}} interests{JSValueGetType(parser.context,interested)==2 && JSValueToBoolean(parser.context,interested)};
    auto plan=property(parser.context,parser.root,"plan");if(JSValueGetType(parser.context,plan)!=4)throw std::runtime_error("Missing immutable creator plan");
    auto exactPlan=valueText(parser.context,plan);if(exactPlan.size()>32*1024*1024)throw std::runtime_error("Creator plan exceeds limit");
    auto planText=WKStringCreateWithUTF8CString(exactPlan.c_str());try{configure(planText);}catch(...){WKRelease(planText);throw;}WKRelease(planText);
    auto apply=[&](const char* key,bool hosts){
        auto list=object(parser.context,property(parser.context,parser.root,key));auto count=length(parser.context,list,64);
        // One extension's bad row must not affect the other extensions.
        for(unsigned index=0;index<count;index++)try{
            Ref error=nullptr;auto item=JSObjectGetPropertyAtIndex(parser.context,list,index,nullptr);auto serialized=JSValueCreateJSONString(parser.context,item,0,&error);if(error || !serialized)throw std::runtime_error("Invalid initial extension state");
            std::string json;try{json=jsText(serialized);}catch(...){JSStringRelease(serialized);throw;}JSStringRelease(serialized);
            auto text=WKStringCreateWithUTF8CString(json.c_str());try{if(hosts)updateOptionalHosts(text,true);else updateRegisteredScripts(text,true);}catch(...){WKRelease(text);throw;}WKRelease(text);
        }catch(...){status("Initial state of one extension rejected");}
    };
    for(auto hosts:{true,false})try{apply(hosts?"optionalHosts":"registeredScripts",hosts);}catch(...){status("Initial extension state rejected");}
}
static void receivedToPage(Ref,Ref page,Ref name,Ref data,const void*) {
    if(wkText(name)=="FluentExtensions.Event"){try{event(data,page);}catch(...){status("Targeted extension event rejected");}return;}
    try {
        auto menuName=wkText(name);
        if(requestPageMessage(page,menuName,data))return;
        if(menuName=="__EngineExtensionCreationRetireV2" || menuName=="__EngineExtensionCreationRetireV1"){
            // Engine has retired native authority before this control. Cleanup
            // happens synchronously before its typed V2 acknowledgement returns.
            activeTabGrants.erase(page);retireContextMenus(page);cancelAutofill(page);cancelFormValues(page);cancelScripts(page);revokeStyles(page,"");revokeDocuments(page);registrations.erase(page);userTabs.erase(page);nativePageBindings.erase(page);return;
        }if(menuName=="FluentExtensions.GrantActiveTab"){grantActiveTab(page,data);return;}
        if(menuName=="FluentExtensions.RegisterPage" || menuName=="FluentExtensions.UnregisterPage")activeTabGrants.erase(page);
        if(menuName=="FluentExtensions.ValidateContextMenu" || menuName=="FluentExtensions.CancelContextMenu"){contextMenuMessage(page,menuName,data);return;}
        if(menuName=="FluentExtensions.RegisterPage" || menuName=="FluentExtensions.RegisterTab" || menuName=="FluentExtensions.UnregisterPage"){retireContextMenus(page);cancelFormValues(page);}
        auto message=wkText(name);if(message=="FluentBrowser.FormValueProbe" || message=="FluentBrowser.FormValueFill" || message=="FluentBrowser.FormValueCancel"){formValueMessage(page,message,data);return;}if(message=="FluentBrowser.AutofillProbe" || message=="FluentBrowser.AutofillFill" || message=="FluentBrowser.AutofillCancel"){autofillMessage(page,message,data);return;}if(message=="FluentExtensions.InsertCSS" || message=="FluentExtensions.RemoveCSS"){styleMessage(page,message,data);return;}if(message=="FluentExtensions.InspectFrames" || message=="FluentExtensions.ExecuteScript" || message=="FluentExtensions.CancelScript"){injectionMessage(page,message,data);return;}if(message=="FluentExtensions.UnregisterPage"){cancelAutofill(page);revokeStyles(page,"");cancelScripts(page);revokeDocuments(page);registrations.erase(page);return;}if(message!="FluentExtensions.RegisterPage" && message!="FluentExtensions.RegisterTab")return;
        auto parser=JSGlobalContextCreate(nullptr);auto source=JSStringCreateWithUTF8CString(wkText(data).c_str());auto parsed=JSValueMakeFromJSONString(parser,source);JSStringRelease(source);
        try {
            auto root=object(parser,parsed);requireCurrentCreationOwner(parser,root);
            if(message=="FluentExtensions.RegisterTab") {
                auto number=[&](const char* key){auto value=property(parser,root,key);Ref error=nullptr;auto numeric=JSValueToNumber(parser,value,&error);if(error || JSValueGetType(parser,value)!=3 || !(numeric>0 && numeric<=std::numeric_limits<int>::max()) || numeric!=static_cast<int>(numeric))throw std::runtime_error("Invalid user-tab identifier");return static_cast<int>(numeric);};
                auto tabId=number("tabId"),windowId=number("windowId");if(!bootstrapCreationPage(page) || windowId!=1 || registrations.count(page) || userTabs.at(page).tabId!=tabId)throw std::runtime_error("Late tab metadata differs from native precreation binding");
                if(auto old=userTabs.find(page);old!=userTabs.end() && (old->second.tabId!=tabId || old->second.windowId!=windowId)){cancelAutofill(page);revokeStyles(page,"");cancelScripts(page);revokeDocuments(page);userTabs.erase(old);}
                auto found=userTabs.find(page);if(found==userTabs.end())found=userTabs.emplace(page,UserTab{tabId,windowId,0,{}}).first;
                for(auto& doc:documents)if(doc->page==page && doc->role=="content") {
                    doc->tabId=tabId;doc->windowId=windowId;if(!doc->mainFrame){auto& children=found->second.childFrames;if(!children.count(doc->frame)){if(found->second.nextFrame==std::numeric_limits<int>::max())throw std::runtime_error("Frame identifier limit");children[doc->frame]=++found->second.nextFrame;}doc->browserFrameId=children.at(doc->frame);}
                }
                JSGlobalContextRelease(parser);return;
            }
            Registration record{optionalText(parser,root,"id"),optionalText(parser,root,"role"),optionalText(parser,root,"urlPrefix"),optionalText(parser,root,"epoch")};
            const bool packageId=record.id.size()==32 && std::all_of(record.id.begin(),record.id.end(),[](unsigned char value){return (value>='0' && value<='9') || (value>='a' && value<='f');});
            const bool privatePrefix=record.urlPrefix.rfind("http://127.0.0.1:",0)==0 || record.urlPrefix=="moz-extension://"+record.id+"/";
            if(!packageId || !extensionFor(record.id) || (record.role!="background" && record.role!="popup" && record.role!="options") || !privatePrefix || record.epoch.empty())throw std::runtime_error("Invalid registered extension page");
            auto logicalId=[&](const char* key){auto value=property(parser,root,key);if(JSValueGetType(parser,value)==0)return -1;Ref error=nullptr;auto number=JSValueToNumber(parser,value,&error);if(error || JSValueGetType(parser,value)!=3 || !(number>= -1 && number<=std::numeric_limits<int>::max()) || number!=static_cast<int>(number))throw std::runtime_error("Invalid owned-window identifier");return static_cast<int>(number);};
            record.tabId=logicalId("tabId");record.windowId=logicalId("windowId");
            if((record.tabId!=-1 || record.windowId!=-1) && (record.role!="options" || record.tabId<=0 || record.windowId<1))throw std::runtime_error("Invalid owned-window binding");
            // Registration can precede first navigation. This stores metadata,
            // not a privileged Document: installDocument/authorized both require
            // current native excluded-role identity and exact logical IDs.
            cancelAutofill(page);revokeStyles(page,"");cancelScripts(page);revokeDocuments(page);userTabs.erase(page);registrations[page]=std::move(record);JSGlobalContextRelease(parser);
        }catch(...){JSGlobalContextRelease(parser);throw;}
    }catch(...){status("Owned extension-page registration rejected");}
}
#include "ExtensionWebRequest.h"
extern "C" __declspec(dllexport) void WKBundleInitialize(Ref injectedBundle,Ref data) {
    try {
        load();bundle=injectedBundle;initializeRequestAPI();BundleClient client{};client.base.version=1;client.created=created;client.destroyed=destroyed;client.received=reinterpret_cast<void*>(received);client.receivedToPage=reinterpret_cast<void*>(receivedToPage);
        WKBundleSetExtensionPagePreparationCallbackV1(bundle,prepareCreation,nullptr);
        WKBundleSetClient(bundle,&client.base);if(data)initializeConfiguration(data);else status("Isolated extension adapter ready; no configuration");
    }catch(...){OutputDebugStringW(L"Fluent extension adapter failed closed during initialization\n");}
}
