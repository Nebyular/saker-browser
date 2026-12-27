// Browser-only saved-value channel. Include after BrowserAutofill.h; the
// password helper and its wire remain unchanged. No renderer/extension API is
// installed. The one plaintext value is a binary WKData field, never source.
#pragma once

struct FormValueWire { std::array<AutofillBytes,8> fields{}; bool overwrite=false; };
// WFWFORMV + LE32 version(1); operation/form/field/document/navigation/URL/
// approved literal-loopback origin/value, then LE32 overwrite(0/1).
static FormValueWire decodeFormValue(const unsigned char* bytes,size_t size){
    if(!bytes || size<16 || size>65536 || memcmp(bytes,"WFWFORMV",8))throw std::runtime_error("Invalid saved-value payload");
    size_t cursor=8;auto read=[&](){if(size-cursor<4)throw std::runtime_error("Truncated saved-value payload");uint32_t result=0;for(unsigned i=0;i<4;i++)result|=static_cast<uint32_t>(bytes[cursor++])<<(8*i);return result;};
    if(read()!=1)throw std::runtime_error("Unsupported saved-value payload");
    constexpr size_t limits[]={128,128,128,128,128,32768,2048,16384};FormValueWire result;
    for(size_t i=0;i<8;i++){
        auto count=read();if(count>limits[i] || count>size-cursor || (i<6 && !count))throw std::runtime_error("Invalid saved-value field");
        auto data=bytes+cursor;if(count && (memchr(data,0,count) || !MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,reinterpret_cast<const char*>(data),static_cast<int>(count),nullptr,0)))throw std::runtime_error("Invalid saved-value UTF8");
        if(i==7 && (memchr(data,'\r',count) || memchr(data,'\n',count)))throw std::runtime_error("Invalid saved-value line break");
        result.fields[i]={data,count};cursor+=count;
    }
    auto overwrite=read();if(overwrite>1 || cursor!=size)throw std::runtime_error("Invalid saved-value payload");result.overwrite=overwrite!=0;return result;
}

// Captured getters/setter belong to an isolated private world. Name/id are only
// chooser hints; target authority is the retained actual form and input node.
// No current value leaves this helper: metadata contains only a nonempty bit.
static constexpr const char* formValueDOM=R"FORMVALUE((()=>{
 'use strict';
 const doc=document,apply=Reflect.apply,desc=Object.getOwnPropertyDescriptor;
 const get=(p,n)=>desc(p,n).get,call=(f,o,...a)=>apply(f,o,a);
 const connected=get(Node.prototype,'isConnected'),owner=get(Node.prototype,'ownerDocument'),parent=get(Node.prototype,'parentElement');
 const value=desc(HTMLInputElement.prototype,'value'),type=get(HTMLInputElement.prototype,'type');
 const form=get(HTMLInputElement.prototype,'form'),ro=get(HTMLInputElement.prototype,'readOnly');
 const autocomplete=get(HTMLInputElement.prototype,'autocomplete'),name=get(HTMLInputElement.prototype,'name');
 const id=get(Element.prototype,'id'),maxLength=get(HTMLInputElement.prototype,'maxLength');
 const formAutocomplete=get(HTMLFormElement.prototype,'autocomplete'),action=get(HTMLFormElement.prototype,'action');
 const elements=get(HTMLFormElement.prototype,'elements'),forms=get(Document.prototype,'forms'),documentURL=get(Document.prototype,'URL');
 const count=get(HTMLCollection.prototype,'length'),item=HTMLCollection.prototype.item;
 const rect=Element.prototype.getBoundingClientRect,matches=Element.prototype.matches,hasAttribute=Element.prototype.hasAttribute,style=getComputedStyle;
 const dispatch=EventTarget.prototype.dispatchEvent,EventCtor=Event,URLCtor=URL;
 const here=()=>call(documentURL,doc),attached=e=>call(connected,e)&&call(owner,e)===doc;
 const visible=e=>{const r=call(rect,e);if(!(r.width>0&&r.height>0))return false;const seen=new Set();let node=e;
   for(let depth=0;node;depth++){if(depth===64||!(node instanceof Element)||seen.has(node))return false;seen.add(node);const s=style(node);if(s.visibility!=='visible'||s.display==='none'||Number(s.opacity)===0||call(hasAttribute,node,'inert'))return false;node=call(parent,node);}return true;};
 const hint=s=>{if(typeof s!=='string'||s.length>128||/[\u0000-\u001f\u007f-\u009f]/.test(s))throw Error('Ineligible hint');return s;};
 // Deliberately narrow. Unknown and security/payment/authentication tokens do
 // not become eligible merely because a site gives the input type=text.
 const safeTokens=new Set(['on','name','given-name','additional-name','family-name','nickname','organization','organization-title','street-address','address-line1','address-line2','address-line3','address-level1','address-level2','address-level3','address-level4','country','country-name','postal-code','language']);
 const safeAutocomplete=s=>{if(typeof s!=='string'||s.length>256)return false;const t=s.toLowerCase().trim().split(/\s+/).filter(Boolean);return t.length===0||(t.length===1&&safeTokens.has(t[0]));};
 const safeAction=f=>{const a=new URLCtor(call(action,f),here()),d=new URLCtor(here());if(a.origin!==d.origin||a.username||a.password)throw Error('Ineligible action');return a.href;};
 // A submit control's formaction replaces the form's action. form.elements
 // leaves out image inputs, so those are found separately.
 const buttonAction=get(HTMLButtonElement.prototype,'formAction'),inputAction=get(HTMLInputElement.prototype,'formAction'),buttonForm=get(HTMLButtonElement.prototype,'form');
 const query=Document.prototype.querySelectorAll,listCount=get(NodeList.prototype,'length'),listItem=NodeList.prototype.item;
 const submitActions=f=>{const found=[],d=new URLCtor(here());
   const check=(e,read)=>{if(!call(hasAttribute,e,'formaction'))return;const a=new URLCtor(call(read,e),here());if(a.origin!==d.origin||a.username||a.password)throw Error('Ineligible submit action');found[found.length]=a.href;};
   const controls=call(elements,f),size=call(count,controls);if(size>256)throw Error('Oversized form');
   for(let i=0;i<size;i++){const e=call(item,controls,i);if(e instanceof HTMLButtonElement){if(call(buttonForm,e)===f)check(e,buttonAction);}else if(e instanceof HTMLInputElement)check(e,inputAction);}
   const images=call(query,doc,'input[type=image]'),total=call(listCount,images);if(total>4096)throw Error('Oversized document');
   for(let i=0;i<total;i++){const e=call(listItem,images,i);if(e instanceof HTMLInputElement&&call(form,e)===f)check(e,inputAction);}
   return JSON.stringify(found);};
 const inspect=r=>{
   const f=r.f,e=r.e;
   if(!(f instanceof HTMLFormElement)||!(e instanceof HTMLInputElement)||!attached(f)||!attached(e)||call(form,e)!==f||call(ro,e)||call(matches,e,':disabled')||!visible(e))throw Error('Ineligible field');
   const t=call(type,e),a=call(autocomplete,e),fa=call(formAutocomplete,f),n=hint(call(name,e)),i=hint(call(id,e)),m=call(maxLength,e);
   if(!['text','search'].includes(t)||!safeAutocomplete(a)||fa.toLowerCase().trim()==='off'||!Number.isInteger(m)||m< -1||m>2147483647)throw Error('Ineligible field');
   const controls=call(elements,f),size=call(count,controls);if(size>256)throw Error('Oversized form');let found=0;
   for(let j=0;j<size;j++){const c=call(item,controls,j);if(c===e)found++;if(c instanceof HTMLInputElement&&call(form,c)===f&&call(type,c)==='password')throw Error('Password form');}
   if(found!==1)throw Error('Ambiguous field');
   return {actionUrl:safeAction(f),submitActions:submitActions(f),nameHint:n,idHint:i,type:t,maxLength:m,nonempty:call(value.get,e).length!==0,autocomplete:a,formAutocomplete:fa};
 };
 const unchanged=(a,b)=>a.actionUrl===b.actionUrl&&a.submitActions===b.submitActions&&a.nameHint===b.nameHint&&a.idHint===b.idHint&&a.type===b.type&&a.maxLength===b.maxLength&&a.autocomplete===b.autocomplete&&a.formAutocomplete===b.formAutocomplete;
 return {
   probe(){const list=call(forms,doc),total=call(count,list),out=[];if(total>128)return out;
     for(let i=0;i<total;i++)try{
       const f=call(item,list,i),controls=call(elements,f),size=call(count,controls);if(size>256)continue;const pending=[];
       for(let j=0;j<size;j++){const e=call(item,controls,j);if(!(e instanceof HTMLInputElement))continue;try{const r={f,e};r.captured=inspect(r);pending.push(r);}catch{}}
       // Do not return an arbitrary prefix when a chooser target set exceeds
       // its bound. The user must narrow the page, not guess an omitted target.
       if(out.length+pending.length>64)return [];out.push(...pending);
     }catch{}return out;
   },
   inspect(r){const m=inspect(r);if(!unchanged(r.captured,m))throw Error('Field changed');return m;},
   fill(r,text,overwrite,expectedAction,expectedURL){
     const m=inspect(r);if(!unchanged(r.captured,m)||here()!==expectedURL||m.actionUrl!==expectedAction||typeof text!=='string'||/[\u0000\r\n]/.test(text)||(m.maxLength>=0&&text.length>m.maxLength)||(!overwrite&&m.nonempty))throw Error('Field changed');
     if(call(value.get,r.e)===text)return 'NoChange';
     call(value.set,r.e,text);
     // The captured built-in setter changes one node before page listeners.
     // A listener may then navigate/detach or change its value; Changed means
     // the selected setter ran, not a guarantee about later webpage behavior.
     try{for(const event of ['input','change']){if(here()!==expectedURL||!attached(r.f)||!attached(r.e)||call(form,r.e)!==r.f)break;call(dispatch,r.e,new EventCtor(event,{bubbles:true,composed:true}));}}catch{}
     return 'Changed';
   }
 };
})())FORMVALUE";

struct FormValueField {std::string formId,fieldId,action;Mutable record=nullptr;};
struct FormValueGrant {
    Ref page=nullptr,frame=nullptr;Mutable context=nullptr,helper=nullptr;
    std::string pageId,operation,document,navigation,url,principal;int tabId=0,windowId=0;ULONGLONG expires=0;
    std::vector<FormValueField> fields;
    ~FormValueGrant(){if(context){for(auto& f:fields)if(f.record)JSValueUnprotect(context,f.record);if(helper)JSValueUnprotect(context,helper);JSGlobalContextRelease(context);}if(frame)WKRelease(frame);}
};
static Ref formValueWorld=nullptr;
static std::unordered_map<Ref,std::shared_ptr<FormValueGrant>> formValueGrants;
static UINT_PTR formValueTimer=0;
static void stopFormValueTimer(){if(formValueGrants.empty()&&formValueTimer){KillTimer(nullptr,formValueTimer);formValueTimer=0;}}
static void CALLBACK expireFormValues(HWND,UINT,UINT_PTR,DWORD){auto now=GetTickCount64();for(auto it=formValueGrants.begin();it!=formValueGrants.end();)if(now>=it->second->expires)it=formValueGrants.erase(it);else ++it;stopFormValueTimer();}
static void cancelFormValues(Ref page,const std::string* operation){auto it=formValueGrants.find(page);if(it!=formValueGrants.end()&&(!operation||operation->empty()||it->second->operation==*operation))formValueGrants.erase(it);stopFormValueTimer();}
static void cancelAllFormValues(){formValueGrants.clear();stopFormValueTimer();}
static bool formValueURL(const std::string& url,const std::string& principal,const std::string& approved,bool filling){
    auto clean=[](const std::string& text){return std::none_of(text.begin(),text.end(),[](char value){auto c=static_cast<unsigned char>(value);return c<32||c==127;});};
    return clean(url)&&clean(principal)&&clean(approved)&&autofillURL(url,principal,approved,filling);
}
static bool formValueCurrent(const FormValueGrant& g){
    if(!g.frame||!g.context||g.pageId.empty()||g.document.empty()||g.document.size()>128||g.navigation.empty()||g.navigation.size()>128)return false;
    auto identities=[&](){auto p=pages.find(g.page);auto t=userTabs.find(g.page);auto s=frameStates.find(g.frame);return GetTickCount64()<g.expires&&g.tabId>0&&g.windowId==1&&p!=pages.end()&&p->second==g.pageId&&!registrations.count(g.page)&&t!=userTabs.end()&&t->second.tabId==g.tabId&&t->second.windowId==g.windowId&&s!=frameStates.end()&&s->second.page==g.page&&s->second.navigationId==g.navigation&&nativeIdentityCurrent(g.page,g.frame,s->second.nativeIdentity)&&WKBundlePageGetMainFrame(g.page)==g.frame&&WKBundleFrameIsMainFrame(g.frame);};
    if(!identities()||!WKBundleFrameCopyExtensionStyleDocumentIdentifierV1||WKBundleFrameGetJavaScriptContextForWorld(g.frame,formValueWorld)!=g.context)return false;
    // Obtaining a context can reenter loaders. Recheck every native identity.
    return identities()&&styleDocument(g.frame)==g.document&&frameUrl(g.frame)==g.url&&origin(g.frame)==g.principal;
}
static Ref formValueCall(FormValueGrant& g,const char* method,const std::vector<Ref>& args){Ref error=nullptr;auto fn=object(g.context,property(g.context,g.helper,method));auto result=JSObjectCallAsFunction(g.context,fn,g.helper,args.size(),args.data(),&error);if(error||!result)throw std::runtime_error("Saved-value field validation failed");return result;}
static void formValueResult(Ref page,const std::string& operation,bool ok,const char* status,const std::string& suffix=""){
    auto t=userTabs.find(page);postJson("FluentBrowser.FormValueResult","{\"operationId\":"+quote(operation)+",\"tabId\":"+std::to_string(t==userTabs.end()?-1:t->second.tabId)+",\"windowId\":"+std::to_string(t==userTabs.end()?-1:t->second.windowId)+",\"ok\":"+(ok?"true":"false")+",\"status\":"+quote(status)+suffix+"}");
}
static void formValueProbe(Ref page,const std::string& operation){
    cancelFormValues(page,nullptr);if(operation.empty()||operation.size()>128||operation.find('\0')!=std::string::npos)throw std::runtime_error("Invalid saved-value operation");
    if(!pages.count(page)||!userTabs.count(page)||registrations.count(page)||userTabs.at(page).tabId<=0||userTabs.at(page).windowId!=1||!WKBundleFrameCopyExtensionStyleDocumentIdentifierV1||formValueGrants.size()>=64)throw std::runtime_error("Saved-value page unavailable");
    auto g=std::make_shared<FormValueGrant>();g->page=page;g->pageId=pages.at(page);auto frame=WKBundlePageGetMainFrame(page);if(!frame||!WKBundleFrameIsMainFrame(frame))throw std::runtime_error("Saved-value main frame unavailable");
    auto& state=trackFrame(page,frame);g->navigation=state.navigationId;g->frame=WKRetain(frame);g->document=styleDocument(frame);g->url=frameUrl(frame);g->principal=origin(frame);g->operation=operation;g->tabId=userTabs.at(page).tabId;g->windowId=userTabs.at(page).windowId;g->expires=GetTickCount64()+30000;
    if(!formValueURL(g->url,g->principal,"",false))throw std::runtime_error("Saved-value secure document required");
    if(!formValueWorld)formValueWorld=WKBundleScriptWorldCreateWorld();if(!formValueWorld)throw std::runtime_error("Saved-value private world unavailable");
    auto context=WKBundleFrameGetJavaScriptContextForWorld(frame,formValueWorld);if(!context)throw std::runtime_error("Saved-value context unavailable");g->context=JSGlobalContextRetain(context);
    if(!formValueCurrent(*g))throw std::runtime_error("Saved-value document changed");
    auto script=JSStringCreateWithUTF8CString(formValueDOM);Ref error=nullptr;auto helper=JSEvaluateScript(context,script,nullptr,nullptr,1,&error);JSStringRelease(script);if(error||!helper)throw std::runtime_error("Saved-value private DOM unavailable");g->helper=object(context,helper);JSValueProtect(context,g->helper);
    AutofillProtected transient(context);auto records=object(context,transient.hold(formValueCall(*g,"probe",{})));std::string json="[";auto size=length(context,records,64);
    for(unsigned i=0;i<size;i++){
        auto record=object(context,JSObjectGetPropertyAtIndex(context,records,i,nullptr));auto metadata=object(context,transient.hold(formValueCall(*g,"inspect",{record})));
        auto text=[&](const char* key){return valueText(context,property(context,metadata,key));};auto action=text("actionUrl");if(!formValueURL(action,g->principal,"",false))continue;
        auto max=JSValueToNumber(context,property(context,metadata,"maxLength"),nullptr);if(!(max>= -1&&max<=2147483647)||max!=static_cast<int64_t>(max))throw std::runtime_error("Invalid saved-value field bound");
        FormValueField f{token('v'),token('q'),action,record};g->fields.push_back(f);JSValueProtect(context,record);if(json.size()>1)json+=",";
        json+="{\"formId\":"+quote(f.formId)+",\"fieldId\":"+quote(f.fieldId)+",\"actionUrl\":"+quote(action)+",\"nameHint\":"+quote(text("nameHint"))+",\"idHint\":"+quote(text("idHint"))+",\"type\":"+quote(text("type"))+",\"maxLength\":"+std::to_string(static_cast<int64_t>(max))+",\"nonempty\":"+(JSValueToBoolean(context,property(context,metadata,"nonempty"))?"true":"false")+"}";
    }
    json+="]";if(!formValueCurrent(*g))throw std::runtime_error("Saved-value document changed");formValueGrants[page]=g;if(!formValueTimer)formValueTimer=SetTimer(nullptr,0,1000,expireFormValues);if(!formValueTimer){cancelFormValues(page,nullptr);throw std::runtime_error("Saved-value expiry unavailable");}
    formValueResult(page,operation,true,"Ready",",\"documentId\":"+quote(g->document)+",\"navigationId\":"+quote(g->navigation)+",\"url\":"+quote(g->url)+",\"isMainFrame\":true,\"fields\":"+json);
}
static void formValueFill(Ref page,Ref data){
    // Every attempt consumes its one grant, even malformed payloads/wrong IDs.
    auto it=formValueGrants.find(page);auto g=it==formValueGrants.end()?std::shared_ptr<FormValueGrant>{}:it->second;cancelFormValues(page,nullptr);std::string operation=g?g->operation:"";
    bool mutationCallStarted=false;
    try{
        if(!data||WKGetTypeID(data)!=WKDataGetTypeID())throw std::runtime_error("Expected saved-value bytes");auto wire=decodeFormValue(WKDataGetBytes(data),WKDataGetSize(data));operation=autofillText(wire.fields[0]);
        if(!g||!formValueCurrent(*g)){formValueResult(page,operation,false,"Expired");return;}
        if(g->operation!=operation||g->document!=autofillText(wire.fields[3])||g->navigation!=autofillText(wire.fields[4])||g->url!=autofillText(wire.fields[5]))throw std::runtime_error("Saved-value binding changed");
        auto formId=autofillText(wire.fields[1]),fieldId=autofillText(wire.fields[2]),approved=autofillText(wire.fields[6]);auto f=std::find_if(g->fields.begin(),g->fields.end(),[&](const FormValueField& field){return field.formId==formId&&field.fieldId==fieldId;});
        if(f==g->fields.end()||!formValueURL(g->url,g->principal,approved,true)||!formValueURL(f->action,g->principal,approved,true))throw std::runtime_error("Saved-value field unauthorized");
        AutofillSecret secret(wire.fields[7]);auto s=JSStringCreateWithCharacters(secret.chars.data(),secret.chars.size());AutofillProtected temporary(g->context);auto value=temporary.hold(JSValueMakeString(g->context,s));JSStringRelease(s);
        auto action=temporary.hold(autofillString(g->context,f->action)),url=temporary.hold(autofillString(g->context,g->url));
        mutationCallStarted=true;
        auto result=valueText(g->context,formValueCall(*g,"fill",{f->record,value,JSValueMakeBoolean(g->context,wire.overwrite),action,url}));
        if(result!="Changed"&&result!="NoChange")throw std::runtime_error("Invalid saved-value result");formValueResult(page,operation,true,result.c_str());
    }catch(const std::exception&){
        // The setter or a later result conversion/reply can fail after changing
        // the node. Once the call starts, reply loss must stay unconfirmed;
        // managed timeout/cancellation already reports that uncertainty.
        if(!mutationCallStarted)formValueResult(page,operation,false,"Refused");
    }
}
static void formValueMessage(Ref page,const std::string& name,Ref data){
    if(name=="FluentBrowser.FormValueFill"){formValueFill(page,data);return;}
    auto parser=JSGlobalContextCreate(nullptr);std::string operation;
    try{if(!parser)throw std::runtime_error("Saved-value parser unavailable");auto json=wkText(data);if(json.size()>1024||json.find('\0')!=std::string::npos)throw std::runtime_error("Invalid saved-value command");auto s=JSStringCreateWithUTF8CString(json.c_str());auto parsed=JSValueMakeFromJSONString(parser,s);JSStringRelease(s);if(!parsed)throw std::runtime_error("Invalid saved-value command");operation=optionalText(parser,object(parser,parsed),"operationId");
        if(name=="FluentBrowser.FormValueCancel")cancelFormValues(page,&operation);else formValueProbe(page,operation);
    }catch(const std::exception&){if(name!="FluentBrowser.FormValueCancel"){cancelFormValues(page,nullptr);formValueResult(page,operation,false,"Refused",",\"fields\":[]");}}
    if(parser)JSGlobalContextRelease(parser);
}
