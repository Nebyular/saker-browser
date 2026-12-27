// Private browser channel, included after the adapter's frame/IPC helpers.
// Only the UI process can send these WKBundle messages. This creates no page or
// extension-world API. Secret data is passed as JS values, never script source.
#pragma once
#pragma comment(lib,"user32.lib")
#include <array>
#include <cstring>

struct AutofillBytes {const unsigned char* data=nullptr;size_t size=0;};
struct AutofillWire {
    std::array<AutofillBytes,8> fields{};bool overwrite=false;
};
// WFWAUTOF + LE32 version(1), then eight LE32 byte-length/UTF8 fields:
// operation, form, document, navigation, URL, approved loopback origin, user,
// password; finally LE32 overwrite(0/1). No terminators or trailing bytes.
static AutofillWire decodeAutofill(const unsigned char* bytes,size_t size){
    if(!bytes || size<16 || size>65536 || memcmp(bytes,"WFWAUTOF",8))throw std::runtime_error("Invalid autofill payload");
    size_t cursor=8;auto read=[&](){if(size-cursor<4)throw std::runtime_error("Truncated autofill payload");uint32_t value=0;for(unsigned i=0;i<4;i++)value|=static_cast<uint32_t>(bytes[cursor++])<<(8*i);return value;};
    if(read()!=1)throw std::runtime_error("Unsupported autofill payload");
    constexpr size_t limits[]={128,128,128,128,32768,2048,4096,16384};AutofillWire result;
    for(size_t i=0;i<8;i++){
        auto count=read();if(count>limits[i] || count>size-cursor || (i<5 && !count))throw std::runtime_error("Invalid autofill field");
        auto data=bytes+cursor;if(count && (memchr(data,0,count) || !MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,reinterpret_cast<const char*>(data),static_cast<int>(count),nullptr,0)))throw std::runtime_error("Invalid autofill UTF8");
        result.fields[i]={data,count};cursor+=count;
    }
    auto overwrite=read();if(overwrite>1 || cursor!=size || (!result.fields[6].size && !result.fields[7].size))throw std::runtime_error("Invalid autofill payload");result.overwrite=overwrite!=0;return result;
}
static std::string autofillText(const AutofillBytes& value){return std::string(reinterpret_cast<const char*>(value.data),value.size);}
struct AutofillSecret {
    std::vector<uint16_t> chars;
    explicit AutofillSecret(const AutofillBytes& value){
        if(!value.size)return;auto count=MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,reinterpret_cast<const char*>(value.data),static_cast<int>(value.size),nullptr,0);
        if(!count)throw std::runtime_error("Invalid credential encoding");chars.resize(count);
        if(MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,reinterpret_cast<const char*>(value.data),static_cast<int>(value.size),reinterpret_cast<wchar_t*>(chars.data()),count)!=count)throw std::runtime_error("Invalid credential encoding");
    }
    AutofillSecret(const AutofillSecret&)=delete;AutofillSecret& operator=(const AutofillSecret&)=delete;
    ~AutofillSecret(){if(!chars.empty())SecureZeroMemory(chars.data(),chars.size()*sizeof(uint16_t));}
};

// Captured built-ins belong to a dedicated private world. Page-defined own
// value setters, named form properties and extension globals are never used.
static constexpr const char* autofillDOM=R"AUTOFILL((()=>{
 'use strict';
 const doc=document, apply=Reflect.apply, desc=Object.getOwnPropertyDescriptor;
 const get=(p,n)=>desc(p,n).get, call=(f,o,...a)=>apply(f,o,a);
 const connected=get(Node.prototype,'isConnected'), owner=get(Node.prototype,'ownerDocument');
 const value=desc(HTMLInputElement.prototype,'value'), type=get(HTMLInputElement.prototype,'type');
 const form=get(HTMLInputElement.prototype,'form'), ro=get(HTMLInputElement.prototype,'readOnly');
 const autocomplete=get(HTMLInputElement.prototype,'autocomplete'), action=get(HTMLFormElement.prototype,'action');
 const elements=get(HTMLFormElement.prototype,'elements'), forms=get(Document.prototype,'forms'), documentURL=get(Document.prototype,'URL');
 const count=get(HTMLCollection.prototype,'length'), item=HTMLCollection.prototype.item;
 const rect=Element.prototype.getBoundingClientRect, matches=Element.prototype.matches;
 const style=getComputedStyle, dispatch=EventTarget.prototype.dispatchEvent, EventCtor=Event, URLCtor=URL;
 const here=()=>call(documentURL,doc);
 const visible=e=>{const r=call(rect,e),s=style(e);return r.width>0&&r.height>0&&s.visibility==='visible'&&s.display!=='none'&&s.opacity!=='0';};
 const tokens=e=>call(autocomplete,e).toLowerCase().split(/\s+/);
 const attached=e=>call(connected,e)&&call(owner,e)===doc;
 const eligible=(e,f)=>e instanceof HTMLInputElement&&attached(e)&&call(form,e)===f&&!call(ro,e)&&!call(matches,e,':disabled')&&visible(e);
 const safeAction=f=>{const a=new URLCtor(call(action,f),here()),d=new URLCtor(here());if(a.origin!==d.origin||a.username||a.password)throw Error('Ineligible form action');return a.href;};
 // A submit control's formaction replaces the form's action. form.elements
 // leaves out image inputs, so those are found separately.
 const buttonAction=get(HTMLButtonElement.prototype,'formAction'),inputAction=get(HTMLInputElement.prototype,'formAction'),buttonForm=get(HTMLButtonElement.prototype,'form');
 const query=Document.prototype.querySelectorAll,listCount=get(NodeList.prototype,'length'),listItem=NodeList.prototype.item,hasAttribute=Element.prototype.hasAttribute;
 const submitActions=f=>{const found=[],d=new URLCtor(here());
   const check=(e,read)=>{if(!call(hasAttribute,e,'formaction'))return;const a=new URLCtor(call(read,e),here());if(a.origin!==d.origin||a.username||a.password)throw Error('Ineligible submit action');found[found.length]=a.href;};
   const controls=call(elements,f),size=call(count,controls);if(size>256)throw Error('Oversized form');
   for(let i=0;i<size;i++){const e=call(item,controls,i);if(e instanceof HTMLButtonElement){if(call(buttonForm,e)===f)check(e,buttonAction);}else if(e instanceof HTMLInputElement)check(e,inputAction);}
   const images=call(query,doc,'input[type=image]'),total=call(listCount,images);if(total>4096)throw Error('Oversized document');
   for(let i=0;i<total;i++){const e=call(listItem,images,i);if(e instanceof HTMLInputElement&&call(form,e)===f)check(e,inputAction);}
   return JSON.stringify(found);};
 const inspect=r=>{
   const f=r.f,u=r.u,p=r.p;
   if(!attached(f)||!visible(f)||!eligible(p,f)||call(type,p)!=='password'||tokens(p).includes('new-password')||tokens(p).includes('one-time-code'))throw Error('Form changed');
   if(u&&(!eligible(u,f)||!['text','email'].includes(call(type,u))||tokens(u).includes('one-time-code')))throw Error('Username field changed');
   // Recount password candidates: a later inserted confirmation field refuses.
   const controls=call(elements,f),n=call(count,controls);if(n>256)throw Error('Form exceeds bound');let passwords=0;
   for(let i=0;i<n;i++){const e=call(item,controls,i);if(e instanceof HTMLInputElement&&eligible(e,f)&&call(type,e)==='password'){if(tokens(e).includes('new-password'))throw Error('Registration form');passwords++;}}
   if(passwords!==1)throw Error('Ambiguous password fields');
   const submits=submitActions(f);if(r.submits===undefined)r.submits=submits;else if(r.submits!==submits)throw Error('Form changed');
   return {actionUrl:safeAction(f),usernamePresent:!!u,passwordPresent:true,usernameNonempty:!!u&&call(value.get,u).length!==0,passwordNonempty:call(value.get,p).length!==0};
 };
 return {
   probe(){const list=call(forms,doc),n=Math.min(call(count,list),128),out=[];
     for(let i=0;i<n&&out.length<16;i++)try{
       const f=call(item,list,i);if(!attached(f)||!visible(f))continue;
       const controls=call(elements,f),size=call(count,controls);if(size>256)continue;
       const pw=[],explicit=[],fallback=[];let registration=false;
       for(let j=0;j<size;j++){const e=call(item,controls,j);if(!(e instanceof HTMLInputElement)||!eligible(e,f))continue;const t=call(type,e),a=tokens(e);
         if(t==='password'){if(a.includes('new-password'))registration=true;else if(!a.includes('one-time-code'))pw.push(e);}
         else if(['text','email'].includes(t)&&!a.includes('one-time-code')){fallback.push(e);if(a.includes('username'))explicit.push(e);}}
       if(registration||pw.length!==1||explicit.length>1||(!explicit.length&&fallback.length>1))continue;
       const r={f,u:explicit[0]||fallback[0]||null,p:pw[0]};inspect(r);out.push(r);
     }catch{}return out;
   },inspect,
   fill(r,user,password,overwrite,expectedAction,expectedURL){
     const m=inspect(r);if(here()!==expectedURL||m.actionUrl!==expectedAction||(!overwrite&&(m.usernameNonempty||m.passwordNonempty)))throw Error('Form changed or already contains data');
     // Both native setters complete before any webpage listener can run.
     if(r.u)call(value.set,r.u,user);call(value.set,r.p,password);
     const fields=r.u?[r.u,r.p]:[r.p];
     for(const e of fields)for(const name of ['input','change']){
       if(here()!==expectedURL||!attached(r.f)||!attached(e)||call(form,e)!==r.f)return true;
       call(dispatch,e,new EventCtor(name,{bubbles:true,composed:true}));
     }return true;
   }
 };
})())AUTOFILL";

struct AutofillForm {std::string id,usernameId,passwordId,action;Mutable record=nullptr;};
struct AutofillProtected {
    Ref context;std::vector<Ref> values;
    explicit AutofillProtected(Ref ctx):context(ctx){}
    Ref hold(Ref value){values.push_back(value);JSValueProtect(context,value);return value;}
    ~AutofillProtected(){for(auto value:values)JSValueUnprotect(context,value);}
};
struct AutofillGrant {
    Ref page=nullptr,frame=nullptr;Mutable context=nullptr,helper=nullptr;
    std::string operation,document,navigation,url,principal;int tabId=0,windowId=0;ULONGLONG expires=0;
    std::vector<AutofillForm> forms;
    ~AutofillGrant(){if(context){for(auto& f:forms)if(f.record)JSValueUnprotect(context,f.record);if(helper)JSValueUnprotect(context,helper);JSGlobalContextRelease(context);}if(frame)WKRelease(frame);}
};
static Ref autofillWorld=nullptr;
static std::unordered_map<Ref,std::shared_ptr<AutofillGrant>> autofillGrants;
static UINT_PTR autofillTimer=0;
static void stopAutofillTimer(){if(autofillGrants.empty() && autofillTimer){KillTimer(nullptr,autofillTimer);autofillTimer=0;}}
static void CALLBACK expireAutofill(HWND,UINT,UINT_PTR,DWORD){auto now=GetTickCount64();for(auto it=autofillGrants.begin();it!=autofillGrants.end();)if(now>=it->second->expires)it=autofillGrants.erase(it);else ++it;stopAutofillTimer();}
static void cancelAutofill(Ref page,const std::string* operation){auto found=autofillGrants.find(page);if(found!=autofillGrants.end() && (!operation || operation->empty() || found->second->operation==*operation))autofillGrants.erase(found);stopAutofillTimer();}
static bool autofillURL(const std::string& url,const std::string& principal,const std::string& approved,bool filling){
    if(url.empty() || url.size()>32768 || url.find('\0')!=std::string::npos || principal.empty() || url.compare(0,principal.size(),principal)!=0 || (url.size()>principal.size() && url[principal.size()]!='/' && url[principal.size()]!='?' && url[principal.size()]!='#'))return false;
    auto text=wide(url);URL_COMPONENTS p{};p.dwStructSize=sizeof(p);p.dwHostNameLength=p.dwUserNameLength=p.dwPasswordLength=static_cast<DWORD>(-1);
    if(text.empty() || !WinHttpCrackUrl(text.c_str(),static_cast<DWORD>(text.size()),0,&p) || p.dwUserNameLength || p.dwPasswordLength)return false;
    if(p.nScheme==INTERNET_SCHEME_HTTPS)return principal.rfind("https://",0)==0;
    auto host=std::wstring(p.lpszHostName,p.dwHostNameLength);return p.nScheme==INTERNET_SCHEME_HTTP && (host==L"127.0.0.1" || host==L"[::1]" || host==L"::1") && principal.rfind("http://",0)==0 && (!filling || approved==principal);
}
static bool autofillCurrent(const AutofillGrant& g){
    auto t=userTabs.find(g.page);auto s=frameStates.find(g.frame);
    if(GetTickCount64()>=g.expires || !pages.count(g.page) || registrations.count(g.page) || t==userTabs.end() || t->second.tabId!=g.tabId || t->second.windowId!=g.windowId || s==frameStates.end() || s->second.page!=g.page || s->second.navigationId!=g.navigation || WKBundlePageGetMainFrame(g.page)!=g.frame || !WKBundleFrameIsMainFrame(g.frame))return false;
    if(!WKBundleFrameCopyExtensionStyleDocumentIdentifierV1 || WKBundleFrameGetJavaScriptContextForWorld(g.frame,autofillWorld)!=g.context)return false;
    // Context creation can synchronously issue loader callbacks; compare again.
    s=frameStates.find(g.frame);return s!=frameStates.end() && s->second.navigationId==g.navigation && nativeIdentityCurrent(g.page,g.frame,s->second.nativeIdentity) && styleDocument(g.frame)==g.document && frameUrl(g.frame)==g.url && origin(g.frame)==g.principal;
}
static Ref autofillCall(AutofillGrant& g,const char* method,const std::vector<Ref>& args){Ref error=nullptr;auto function=object(g.context,property(g.context,g.helper,method));auto result=JSObjectCallAsFunction(g.context,function,g.helper,args.size(),args.data(),&error);if(error || !result)throw std::runtime_error("Autofill form validation failed");return result;}
static Ref autofillString(Ref context,const std::string& value){auto text=JSStringCreateWithUTF8CString(value.c_str());auto result=JSValueMakeString(context,text);JSStringRelease(text);return result;}
static void autofillResult(Ref page,const std::string& op,bool ok,const std::string& suffix,const std::string& error=""){auto tab=userTabs.find(page);postJson("FluentBrowser.AutofillResult","{\"operationId\":"+quote(op)+",\"tabId\":"+std::to_string(tab==userTabs.end()?-1:tab->second.tabId)+",\"ok\":"+(ok?"true":"false")+suffix+(error.empty()?"":",\"error\":"+quote(error))+"}");}
static void autofillProbe(Ref page,const std::string& operation){
    cancelAutofill(page);if(operation.empty() || operation.size()>128 || operation.find('\0')!=std::string::npos)throw std::runtime_error("Invalid autofill operation");
    if(!pages.count(page) || !userTabs.count(page) || registrations.count(page) || !WKBundleFrameCopyExtensionStyleDocumentIdentifierV1 || autofillGrants.size()>=64)throw std::runtime_error("Autofill page unavailable");
    auto g=std::make_shared<AutofillGrant>();g->page=page;auto frame=WKBundlePageGetMainFrame(page);if(!frame || !WKBundleFrameIsMainFrame(frame))throw std::runtime_error("Autofill main frame unavailable");
    auto& state=trackFrame(page,frame);g->navigation=state.navigationId;g->frame=WKRetain(frame);g->document=styleDocument(frame);g->url=frameUrl(frame);g->principal=origin(frame);g->operation=operation;g->tabId=userTabs.at(page).tabId;g->windowId=userTabs.at(page).windowId;g->expires=GetTickCount64()+30000;
    if(!autofillURL(g->url,g->principal,"",false))throw std::runtime_error("Autofill requires a secure same-origin document");
    if(!autofillWorld)autofillWorld=WKBundleScriptWorldCreateWorld();if(!autofillWorld)throw std::runtime_error("Private autofill world unavailable");
    auto context=WKBundleFrameGetJavaScriptContextForWorld(frame,autofillWorld);if(!context)throw std::runtime_error("Autofill context unavailable");g->context=JSGlobalContextRetain(context);
    if(!autofillCurrent(*g))throw std::runtime_error("Autofill document changed");
    auto script=JSStringCreateWithUTF8CString(autofillDOM);Ref error=nullptr;auto helper=JSEvaluateScript(context,script,nullptr,nullptr,1,&error);JSStringRelease(script);if(error || !helper)throw std::runtime_error("Private autofill DOM unavailable");g->helper=object(context,helper);JSValueProtect(context,g->helper);
    auto records=object(context,autofillCall(*g,"probe",{}));JSValueProtect(context,records);std::string formsJson="[";
    try{auto count=length(context,records,16);for(unsigned i=0;i<count;i++){
        auto record=object(context,JSObjectGetPropertyAtIndex(context,records,i,nullptr));AutofillProtected transient(context);auto metadata=object(context,transient.hold(autofillCall(*g,"inspect",{record})));
        auto boolean=[&](const char* name){return JSValueToBoolean(context,property(context,metadata,name));};bool username=boolean("usernamePresent");
        AutofillForm f{token('f'),username?token('u'):"",token('p'),valueText(context,property(context,metadata,"actionUrl")),record};
        if(!autofillURL(f.action,g->principal,"",false))continue;
        g->forms.push_back(f);JSValueProtect(context,record);if(formsJson.size()>1)formsJson+=",";
        formsJson+="{\"formId\":"+quote(f.id)+",\"usernameFieldId\":"+quote(f.usernameId)+",\"passwordFieldId\":"+quote(f.passwordId)+",\"actionUrl\":"+quote(f.action)+",\"usernamePresent\":"+(username?"true":"false")+",\"passwordPresent\":true,\"usernameNonempty\":"+(boolean("usernameNonempty")?"true":"false")+",\"passwordNonempty\":"+(boolean("passwordNonempty")?"true":"false")+"}";
    }}catch(...){JSValueUnprotect(context,records);throw;}JSValueUnprotect(context,records);formsJson+="]";
    if(!autofillCurrent(*g))throw std::runtime_error("Autofill document changed");
    autofillGrants[page]=g;if(!autofillTimer)autofillTimer=SetTimer(nullptr,0,1000,expireAutofill);if(!autofillTimer){cancelAutofill(page);throw std::runtime_error("Autofill expiry unavailable");}
    autofillResult(page,operation,true,",\"documentId\":"+quote(g->document)+",\"navigationId\":"+quote(g->navigation)+",\"url\":"+quote(g->url)+",\"documentUrl\":"+quote(g->url)+",\"isMainFrame\":true,\"forms\":"+formsJson);
}
static void autofillFill(Ref page,Ref data){
    // Consume on every fill attempt, including malformed data and wrong IDs.
    auto found=autofillGrants.find(page);auto g=found==autofillGrants.end()?std::shared_ptr<AutofillGrant>{}:found->second;cancelAutofill(page);std::string operation=g?g->operation:"";
    try{
        if(!data || WKGetTypeID(data)!=WKDataGetTypeID())throw std::runtime_error("Expected binary autofill payload");auto wire=decodeAutofill(WKDataGetBytes(data),WKDataGetSize(data));operation=autofillText(wire.fields[0]);
        if(!g || g->operation!=operation || g->document!=autofillText(wire.fields[2]) || g->navigation!=autofillText(wire.fields[3]) || g->url!=autofillText(wire.fields[4]) || !autofillCurrent(*g))throw std::runtime_error("Autofill grant expired or changed");
        auto approved=autofillText(wire.fields[5]),id=autofillText(wire.fields[1]);auto form=std::find_if(g->forms.begin(),g->forms.end(),[&](const AutofillForm& f){return f.id==id;});
        if(form==g->forms.end() || !autofillURL(g->url,g->principal,approved,true) || !autofillURL(form->action,g->principal,approved,true))throw std::runtime_error("Autofill form is not authorized");
        AutofillSecret user(wire.fields[6]),password(wire.fields[7]);auto us=JSStringCreateWithCharacters(user.chars.data(),user.chars.size()),ps=JSStringCreateWithCharacters(password.chars.data(),password.chars.size());
        AutofillProtected temporary(g->context);auto uv=temporary.hold(JSValueMakeString(g->context,us));auto pv=temporary.hold(JSValueMakeString(g->context,ps));JSStringRelease(us);JSStringRelease(ps);
        auto action=temporary.hold(autofillString(g->context,form->action));auto url=temporary.hold(autofillString(g->context,g->url));
        auto result=autofillCall(*g,"fill",{form->record,uv,pv,JSValueMakeBoolean(g->context,wire.overwrite),action,url});if(!JSValueToBoolean(g->context,result))throw std::runtime_error("Autofill did not complete");
        autofillResult(page,operation,true,",\"filled\":true");
    }catch(const std::exception& error){autofillResult(page,operation,false,",\"filled\":false",error.what());}
}
static void autofillMessage(Ref page,const std::string& name,Ref data){
    if(name=="FluentBrowser.AutofillFill"){autofillFill(page,data);return;}
    auto parser=JSGlobalContextCreate(nullptr);std::string operation;
    try{auto json=wkText(data);if(json.size()>1024)throw std::runtime_error("Oversized autofill command");auto text=JSStringCreateWithUTF8CString(json.c_str());auto value=JSValueMakeFromJSONString(parser,text);JSStringRelease(text);if(!value)throw std::runtime_error("Invalid autofill command");operation=optionalText(parser,object(parser,value),"operationId");
        if(name=="FluentBrowser.AutofillCancel")cancelAutofill(page,&operation);else autofillProbe(page,operation);
    }catch(const std::exception& error){if(name!="FluentBrowser.AutofillCancel"){cancelAutofill(page);autofillResult(page,operation,false,",\"forms\":[]",error.what());}}
    JSGlobalContextRelease(parser);
}
