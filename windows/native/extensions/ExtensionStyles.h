// Included only by ExtensionAdapter.cpp, after its private frame/IPC helpers.
// True engine styles only. No DOM fallback and no engine C++ ABI.
#pragma once
#include <cctype>
struct StyleLease {
    Ref frame=nullptr,world=nullptr;Mutable context=nullptr;std::string document;
    ~StyleLease(){if(context)JSGlobalContextRelease(context);if(world)WKRelease(world);if(frame)WKRelease(frame);}
};
struct StyleSource {std::string identity,url,source;bool file;};
struct StyleRecord {
    Ref page;std::string id,frameId,navigation,key;int browserFrameId;unsigned origin;
    std::shared_ptr<StyleLease> lease;std::shared_ptr<StyleSource> source;
    bool active=false,revoked=false;
};
struct StyleWork {std::shared_ptr<StyleRecord> record;bool create=false,done=false;};
static void pruneStyleDocuments(Ref page,Ref frame,const std::string& currentDocument);
struct StyleOperation {
    Ref page;std::string id,operationId;int phase;bool insert,about;
    uint64_t sequence=0;
    std::vector<StyleWork> work;
};
static std::vector<std::shared_ptr<StyleRecord>> styleRecords;
static std::unordered_map<std::string,std::weak_ptr<StyleSource>> styleSources;
static std::unordered_map<std::string,std::shared_ptr<StyleOperation>> styleOperations;
static uint64_t nextStyleSequence=0;
static bool pumpingStyles=false;
static std::unordered_set<Ref> stylePumpPages;
static bool stylesAvailable(){return WKBundleFrameCopyExtensionStyleDocumentIdentifierV1 && WKBundleFrameAddExtensionStyleSheetV1 && WKBundleFrameRemoveExtensionStyleSheetV1;}
static size_t styleOperationCount(){return styleOperations.size();}
static bool styleHex(const std::string& text,size_t count){return text.size()==count && std::all_of(text.begin(),text.end(),[](unsigned char c){return c>='0' && c<='9' || c>='a' && c<='f';});}
static bool styleWireText(const std::string& text,size_t limit){return text.size()<=limit && text.find('\0')==std::string::npos;}
static bool styleFileURL(const std::string& url){
    if(!styleWireText(url,4096) || (url.rfind("http://127.0.0.1:",0)!=0 && url.rfind("moz-extension://",0)!=0) || url.find_first_of("?#\\")!=std::string::npos)return false;
    for(size_t i=0;i<url.size();i++){auto c=static_cast<unsigned char>(url[i]);if(c<=32 || c>=127)return false;if(c=='%'){if(i+2>=url.size() || !isxdigit(static_cast<unsigned char>(url[i+1])) || !isxdigit(static_cast<unsigned char>(url[i+2])))return false;i+=2;}}
    auto lower=url;std::transform(lower.begin(),lower.end(),lower.begin(),[](unsigned char c){return static_cast<char>(tolower(c));});
    if(lower.find("%2e")!=std::string::npos || lower.find("%2f")!=std::string::npos || lower.find("%5c")!=std::string::npos || lower.find("%00")!=std::string::npos || lower.find("/../")!=std::string::npos || lower.find("/./")!=std::string::npos)return false;
    // This is a stylesheet base, never an extension API grant. The command
    // below additionally binds the native-origin prefix to its UI-owned ID.
    if(url.rfind("moz-extension://",0)==0)return url.size()>=49 && styleHex(url.substr(16,32),32) && url[48]=='/';
    auto value=wide(url);URL_COMPONENTS parts{};parts.dwStructSize=sizeof(parts);parts.dwHostNameLength=parts.dwUserNameLength=parts.dwPasswordLength=parts.dwUrlPathLength=parts.dwExtraInfoLength=static_cast<DWORD>(-1);
    return WinHttpCrackUrl(value.c_str(),static_cast<DWORD>(value.size()),0,&parts) && parts.nScheme==INTERNET_SCHEME_HTTP && std::wstring(parts.lpszHostName,parts.dwHostNameLength)==L"127.0.0.1" && !parts.dwUserNameLength && !parts.dwPasswordLength && !parts.dwExtraInfoLength;
}
static std::string styleDocument(Ref frame){
    auto value=WKBundleFrameCopyExtensionStyleDocumentIdentifierV1(frame);if(!value)throw std::runtime_error("CSS target unavailable");
    std::string result;try{result=wkText(value);}catch(...){WKRelease(value);throw;}WKRelease(value);
    if(result.empty() || !styleWireText(result,128))throw std::runtime_error("CSS target unavailable");return result;
}
static std::shared_ptr<StyleLease> styleLease(Ref frame,Ref world){
    auto result=std::make_shared<StyleLease>();result->frame=WKRetain(frame);result->world=WKRetain(world);
    auto context=WKBundleFrameGetJavaScriptContextForWorld(frame,world);if(!context)throw std::runtime_error("CSS target unavailable");
    result->context=JSGlobalContextRetain(context);result->document=styleDocument(frame);return result;
}
static bool styleGeneration(const StyleRecord& record){
    auto state=frameStates.find(record.lease->frame);
    return pages.count(record.page) && userTabs.count(record.page) && !registrations.count(record.page) && state!=frameStates.end() && state->second.page==record.page && state->second.navigationId==record.navigation && nativeIdentityCurrent(record.page,record.lease->frame,state->second.nativeIdentity)
        && frames.count(record.lease->frame) && frames.at(record.lease->frame)==record.frameId && frameNumber(record.page,record.lease->frame)==record.browserFrameId;
}
static bool styleAuthorized(const StyleRecord& record,bool about){
    if(!stylesAvailable() || !styleGeneration(record))return false;
    auto extension=extensionFor(record.id);if(!extension || !extension->styleSheets || extension->world!=record.lease->world)return false;
    try{return frameHostAllowed(*extension,record.lease->frame,effectiveUrl(record.lease->frame,about));}catch(...){return false;}
}
static bool styleCurrent(const StyleRecord& record,const StyleLease& lease){
    if(!styleGeneration(record))return false;
    if(WKBundleFrameGetJavaScriptContextForWorld(lease.frame,lease.world)!=lease.context)return false;
    auto current=styleDocument(lease.frame);pruneStyleDocuments(record.page,lease.frame,current);
    return styleGeneration(record) && current==record.lease->document && lease.document==record.lease->document;
}
static bool sameStyle(const StyleRecord& a,const StyleRecord& b){
    return a.id==b.id && a.page==b.page && a.frameId==b.frameId && a.navigation==b.navigation && a.lease->document==b.lease->document && a.origin==b.origin && a.source->identity==b.source->identity && a.source->url==b.source->url;
}
static std::shared_ptr<StyleRecord> lastStyle(const StyleRecord& target){
    for(auto item=styleRecords.rbegin();item!=styleRecords.rend();++item)if((*item)->active && sameStyle(**item,target))return *item;return {};
}
static void forgetStyle(const std::shared_ptr<StyleRecord>& record){
    record->active=false;record->revoked=true;styleRecords.erase(std::remove(styleRecords.begin(),styleRecords.end(),record),styleRecords.end());
}
static bool removeEngineStyle(const std::shared_ptr<StyleRecord>& record){
    if(!stylesAvailable() || !styleGeneration(*record))return false;
    // A CSS sheet belongs to the Document, not to a particular JS global. A
    // replaced isolated global may be refreshed only inside that SAME Document.
    auto lease=styleLease(record->lease->frame,record->lease->world);
    if(!styleCurrent(*record,*lease))return false;
    auto document=WKStringCreateWithUTF8CString(lease->document.c_str()),key=WKStringCreateWithUTF8CString(record->key.c_str());
    auto result=WKBundleFrameRemoveExtensionStyleSheetV1(lease->frame,document,lease->world,lease->context,key,record->origin);
    WKRelease(key);WKRelease(document);return result;
}
// Manifest CSS uses the same engine interface and text-source key form as
// insertCSS, with author origin. It lives as long as the document.
static bool addContentStyle(Ref frame,Ref world,Ref context,const std::string& id,const std::string& css){
    if(!stylesAvailable() || !styleHex(id,32) || !styleWireText(css,css.size()))return false;
    try{
        FrameLease frameLease(frame);const auto document=styleDocument(frame);
        static uint64_t sheet=0;static const char* digits="0123456789abcdef";std::string number(32,'0');auto value=++sheet;for(size_t index=32;value;value>>=4)number[--index]=digits[value&15];
        auto documentText=WKStringCreateWithUTF8CString(document.c_str()),key=WKStringCreateWithUTF8CString(("data:text/css,#fluent-extension-style-v1-0"+id+number).c_str()),source=WKStringCreateWithUTF8CString(css.c_str());
        const auto added=WKBundleFrameAddExtensionStyleSheetV1(frame,documentText,world,const_cast<Mutable>(context),key,0,source);
        WKRelease(source);WKRelease(key);WKRelease(documentText);return added;
    }catch(...){return false;}
}
static void finishStyle(const std::string& key,const std::string& error=""){
    auto found=styleOperations.find(key);if(found==styleOperations.end())return;auto operation=found->second;styleOperations.erase(found);
    std::string results="[";for(auto& item:operation->work)if(item.done){if(results.size()>1)results+=",";results+="{\"frameId\":"+quote(item.record->frameId)+",\"browserFrameId\":"+std::to_string(item.record->browserFrameId)+",\"undefinedMarker\":true}";}results+="]";
    postJson("FluentExtensions.ScriptResult","{\"operationId\":"+quote(operation->operationId)+",\"id\":"+quote(operation->id)+",\"pageId\":"+quote(pages.count(operation->page)?pages.at(operation->page):"")+",\"results\":"+results+(error.empty()?"":",\"error\":"+quote(error))+"}");
}
static void pruneStyleDocuments(Ref page,Ref frame,const std::string& currentDocument){
    // document.open/replacement can outpace the adapter's frame clock. Never
    // let an old UUID supply identity, quota or a live file-cache ownership.
    auto records=styleRecords;for(auto& record:records)if(record->page==page && record->lease->frame==frame && record->lease->document!=currentDocument)forgetStyle(record);
    std::vector<std::string> keys;for(auto& pair:styleOperations)if(pair.second->page==page && std::any_of(pair.second->work.begin(),pair.second->work.end(),[&](const StyleWork& work){return work.record->lease->frame==frame && work.record->lease->document!=currentDocument;}))keys.push_back(pair.first);
    for(auto& key:keys)finishStyle(key,"CSS target changed");
}
static void cancelStyleOperation(Ref page,const std::string& key){auto found=styleOperations.find(key);if(found!=styleOperations.end() && found->second->page==page)finishStyle(key,"CSS operation cancelled");}
static void cancelStyles(Ref page,Ref frame,const std::string* id){
    std::vector<std::string> keys;for(auto& pair:styleOperations)if(pair.second->page==page && (!id || pair.second->id==*id) && (!frame || std::any_of(pair.second->work.begin(),pair.second->work.end(),[&](const StyleWork& item){return item.record->lease->frame==frame;})))keys.push_back(pair.first);
    for(auto& key:keys)finishStyle(key,"CSS operation cancelled");
}
static void retireStyles(Ref page,Ref frame,const std::string& navigation){
    cancelStyles(page,frame,nullptr);auto snapshot=styleRecords;
    for(auto& record:snapshot)if(record->page==page && record->lease->frame==frame && record->navigation==navigation)forgetStyle(record);
}
// Negative-only cleanup of an already-owned sheet: use the retained exact
// lease/key without creating a new world or requiring retired positive authority.
static bool removeEngineStyleForRetirement(const std::shared_ptr<StyleRecord>& record){
    auto lease=record->lease;if(!stylesAvailable() || !lease || !lease->frame || !lease->world || !lease->context || lease->document.empty() || record->key.empty())return false;
    auto document=WKStringCreateWithUTF8CString(lease->document.c_str()),key=WKStringCreateWithUTF8CString(record->key.c_str());
    auto result=WKBundleFrameRemoveExtensionStyleSheetV1(lease->frame,document,lease->world,lease->context,key,record->origin);WKRelease(key);WKRelease(document);return result;
}
static void revokeStyles(Ref page,const std::string& id){
    cancelStyles(page,nullptr,id.empty()?nullptr:&id);auto snapshot=styleRecords;
    for(auto& record:snapshot)if(record->page==page && (id.empty() || record->id==id)){const bool active=record->active;forgetStyle(record);try{if(active && !removeEngineStyleForRetirement(record))status("Retired CSS lease released; prior sheet no longer targetable for visual removal");}catch(...){status("Retired CSS lease released; visual removal not confirmed");}}
}
static bool styleQuota(const std::vector<std::shared_ptr<StyleRecord>>& proposed,const StyleOperation* ignore=nullptr){
    std::vector<std::shared_ptr<StyleRecord>> accounted;for(auto& record:styleRecords)if(record->active)accounted.push_back(record);
    for(auto& pair:styleOperations)if(pair.second.get()!=ignore)for(auto& work:pair.second->work)if(work.create && !work.done && !work.record->active)accounted.push_back(work.record);
    for(auto& record:proposed)accounted.push_back(record);
    for(auto& candidate:proposed){
        size_t extensionCount=0,frameCount=0,bytes=0;
        for(auto& record:accounted){if(record->id==candidate->id){++extensionCount;bytes+=record->source->source.size();}if(record->page==candidate->page && record->lease->frame==candidate->lease->frame && record->navigation==candidate->navigation)++frameCount;}
        if(extensionCount>512 || frameCount>128 || bytes>4*1024*1024)return false;
    }
    return true;
}
static bool styleCacheInUse(const std::shared_ptr<StyleSource>& source){
    bool used=false;auto records=styleRecords;
    for(auto& record:records)if(record->active && record->source==source){bool current=false;try{current=styleGeneration(*record) && styleDocument(record->lease->frame)==record->lease->document;}catch(...){}if(current)used=true;else forgetStyle(record);}
    std::vector<std::string> expired;for(auto& pair:styleOperations){bool owner=false,invalid=false;for(auto& work:pair.second->work)if(!work.done && work.record->source==source){bool current=false;try{current=styleGeneration(*work.record) && styleDocument(work.record->lease->frame)==work.record->lease->document;}catch(...){}if(current)owner=true;else invalid=true;}if(invalid)expired.push_back(pair.first);else if(owner)used=true;}
    for(auto& key:expired)finishStyle(key,"CSS target changed");return used;
}
static std::shared_ptr<StyleSource> styleSource(const std::string& id,unsigned origin,const std::string& identity,const std::string& url,const std::string& source,bool hasSource,bool loadError){
    const bool file=identity.rfind("file:",0)==0;
    auto key=id+"\n"+std::to_string(origin)+"\n"+identity+"\n"+url;
    if(auto found=styleSources.find(key);found!=styleSources.end())if(auto cached=found->second.lock())if(styleCacheInUse(cached)){if(!file && (!hasSource || cached->source!=source))throw std::runtime_error("CSS identity mismatch");return cached;}
    if(!hasSource || loadError || !styleWireText(source,256*1024))throw std::runtime_error("CSS source unavailable");
    auto result=std::make_shared<StyleSource>(StyleSource{identity,url,source,file});
    if(styleSources.size()%64==0)for(auto item=styleSources.begin();item!=styleSources.end();)if(item->second.expired())item=styleSources.erase(item);else ++item;
    styleSources[key]=result;return result;
}
static bool styleOperationCurrent(const std::string& key,const std::shared_ptr<StyleOperation>& operation){auto found=styleOperations.find(key);return found!=styleOperations.end() && found->second==operation;}
static void pumpStylePage(Ref page){
    std::vector<std::string> keys;for(auto& pair:styleOperations)if(pair.second->page==page)keys.push_back(pair.first);
    std::sort(keys.begin(),keys.end(),[](const std::string& a,const std::string& b){return styleOperations.at(a)->sequence<styleOperations.at(b)->sequence;});
    for(auto& key:keys){
        auto found=styleOperations.find(key);if(found==styleOperations.end())continue;auto operation=found->second;
        try {
            // A previously duplicate insert may need a new entry if its old
            // sheet was removed while this operation waited for its phase.
            std::vector<std::shared_ptr<StyleRecord>> proposed;
            for(auto& work:operation->work)if(!work.done){work.create=operation->insert && !(work.record->source->source.empty() && !work.record->source->file) && !lastStyle(*work.record);if(work.create)proposed.push_back(work.record);}
            if(!styleQuota(proposed,operation.get()))throw std::runtime_error("CSS registry quota");
            for(size_t i=0;i<operation->work.size();i++){
                auto& work=operation->work[i];if(work.done)continue;auto record=work.record;
                auto state=frameStates.find(record->lease->frame);if(state==frameStates.end() || state->second.navigationId!=record->navigation)throw std::runtime_error("CSS target changed");
                if(state->second.phase<operation->phase)continue;
                if(!styleAuthorized(*record,operation->about) || !styleCurrent(*record,*record->lease))throw std::runtime_error("CSS target changed");
                if(!executionReady(page,record->lease->frame,record->id,operation->operationId,record->navigation,record->lease->document)
                    || !styleOperationCurrent(key,operation) || !styleCurrent(*record,*record->lease))throw std::runtime_error("CSS execution permission changed");
                if(!styleOperationCurrent(key,operation))break;
                auto existing=lastStyle(*record);
                if(existing && !record->source->file && existing->source->source!=record->source->source)throw std::runtime_error("CSS identity mismatch");
                if(operation->insert){
                    if(!existing && !(record->source->source.empty() && !record->source->file)){
                        if(record->key.empty())throw std::runtime_error("CSS key unavailable");
                        // Publish shared ownership before a reentrant engine
                        // call. Revocation can see/retire this in-flight record.
                        record->active=true;styleRecords.push_back(record);
                        auto document=WKStringCreateWithUTF8CString(record->lease->document.c_str()),styleKey=WKStringCreateWithUTF8CString(record->key.c_str()),source=WKStringCreateWithUTF8CString(record->source->source.c_str());
                        auto added=WKBundleFrameAddExtensionStyleSheetV1(record->lease->frame,document,record->lease->world,record->lease->context,styleKey,record->origin,source);
                        WKRelease(source);WKRelease(styleKey);WKRelease(document);
                        if(!added){forgetStyle(record);throw std::runtime_error("CSS engine operation unavailable");}
                        // An engine context getter may reenter revocation before
                        // finishing insertion. Remove again with held leases.
                        if(record->revoked || !styleAuthorized(*record,operation->about)){forgetStyle(record);try{removeEngineStyleForRetirement(record);}catch(...){}throw std::runtime_error("CSS target changed");}
                    }
                }else if(existing){
                    forgetStyle(existing);if(!removeEngineStyle(existing))throw std::runtime_error("CSS engine operation unavailable");
                }
                work.done=true;if(!styleOperationCurrent(key,operation))break;
            }
            if(styleOperationCurrent(key,operation) && std::all_of(operation->work.begin(),operation->work.end(),[](const StyleWork& item){return item.done;}))finishStyle(key);
        }catch(...){finishStyle(key,"CSS operation unavailable or target changed");}
    }
}
static void pumpStyles(Ref page){
    // Reentrant commands may be prepared while an engine Add is on the stack,
    // but cannot report duplicate success until that Add's outcome is known.
    stylePumpPages.insert(page);if(pumpingStyles)return;pumpingStyles=true;
    try{while(!stylePumpPages.empty()){auto next=*stylePumpPages.begin();stylePumpPages.erase(next);pumpStylePage(next);}}catch(...){pumpingStyles=false;throw;}
    pumpingStyles=false;
}
static void styleMessage(Ref page,const std::string& name,Ref data){
    auto parser=JSGlobalContextCreate(nullptr);std::string id,operationId;
    try{
        auto json=wkText(data);if(json.size()>2*1024*1024)throw std::runtime_error("CSS command quota");auto text=JSStringCreateWithUTF8CString(json.c_str());auto parsed=JSValueMakeFromJSONString(parser,text);JSStringRelease(text);if(!parsed)throw std::runtime_error("CSS command invalid");
        auto root=object(parser,parsed);id=optionalText(parser,root,"id");operationId=optionalText(parser,root,"operationId");auto extension=extensionFor(id);
        if(!stylesAvailable() || !extension || !extension->styleSheets || !styleHex(id,32) || operationId.empty() || !styleWireText(operationId,128) || !userTabs.count(page) || registrations.count(page))throw std::runtime_error("CSS unavailable");
        auto key=operationKey(id,operationId);if(scriptOperations.size()+styleOperations.size()>=128 || scriptOperations.count(key) || styleOperations.count(key))throw std::runtime_error("CSS operation quota");
        auto identity=optionalText(parser,root,"identity"),url=optionalText(parser,root,"sourceUrl"),prefix=optionalText(parser,root,"resourcePrefix"),sheet=optionalText(parser,root,"sheetId");
        auto originValue=integer(parser,root,"origin",-1);if(originValue<0 || originValue>1 || !styleHex(sheet,32) || !styleWireText(identity,4096) || !styleWireText(url,4096))throw std::runtime_error("CSS identity invalid");
        bool file=identity.rfind("file:",0)==0,code=identity.rfind("code:",0)==0 && styleHex(identity.substr(5),64);
        if(!file && !code || file && (identity.size()<=5 || !styleFileURL(url) || prefix.size()>2048 || !styleFileURL(prefix) || prefix.back()!='/' || url.rfind(prefix,0)!=0 || prefix.find('/',7)==prefix.size()-1 || prefix.rfind("moz-extension://",0)==0 && prefix!="moz-extension://"+id+"/") || code && url!="data:text/css,")throw std::runtime_error("CSS base invalid");
        auto sourceValue=property(parser,root,"source");bool hasSource=JSValueGetType(parser,sourceValue)==4;auto source=hasSource?valueText(parser,sourceValue):"";
        auto runAt=optionalText(parser,root,"runAt");if(runAt!="document_start" && runAt!="document_end" && runAt!="document_idle")throw std::runtime_error("CSS phase invalid");
        auto operation=std::make_shared<StyleOperation>();operation->page=page;operation->id=id;operation->operationId=operationId;operation->insert=name=="FluentExtensions.InsertCSS";operation->about=JSValueToBoolean(parser,property(parser,root,"matchAboutBlank"));operation->phase=runAt=="document_start"?0:runAt=="document_end"?1:2;operation->sequence=++nextStyleSequence;
        auto targets=object(parser,property(parser,root,"targets"));auto count=length(parser,targets,64);if(!count)throw std::runtime_error("CSS targets missing");std::unordered_set<Ref> unique;std::vector<std::shared_ptr<StyleRecord>> proposed;
        // Preflight every selected host, document, key and reservation before
        // the first engine stylesheet mutation. Phases execute separately later.
        for(unsigned i=0;i<count;i++){
            auto target=object(parser,JSObjectGetPropertyAtIndex(parser,targets,i,nullptr));auto frameId=optionalText(parser,target,"frameId"),navigation=optionalText(parser,target,"navigationId");auto number=integer(parser,target,"browserFrameId",-1);
            Ref frame=nullptr;for(auto& pair:frames)if(pair.second==frameId){frame=pair.first;break;}auto state=frameStates.find(frame);
            if(!frame || !unique.insert(frame).second || state==frameStates.end() || state->second.page!=page || state->second.navigationId!=navigation || frameNumber(page,frame)!=number || !frameHostAllowed(*extension,frame,effectiveUrl(frame,operation->about)))throw std::runtime_error("CSS target invalid");
            auto world=extension->world;auto lease=styleLease(frame,world);
            auto record=std::make_shared<StyleRecord>(StyleRecord{page,id,frameId,navigation,"",number,static_cast<unsigned>(originValue),lease,{},false,false});
            if(!styleAuthorized(*record,operation->about) || !styleCurrent(*record,*lease))throw std::runtime_error("CSS target changed");
            operation->work.push_back({record,false,false});extension=extensionFor(id);if(!extension || !extension->styleSheets || extension->world!=world)throw std::runtime_error("CSS authority changed");
        }
        // Pruning actual UUIDs above precedes cache lookup, so an obsolete
        // Document cannot mask a source-load error for its replacement.
        auto cached=styleSource(id,static_cast<unsigned>(originValue),identity,url,source,hasSource,!optionalText(parser,root,"sourceLoadError").empty());
        for(auto& work:operation->work){auto record=work.record;record->source=cached;work.create=operation->insert && !(cached->source.empty() && code) && !lastStyle(*record);
            if(operation->insert && !(cached->source.empty() && code)){record->key=url+"#fluent-extension-style-v1-"+std::to_string(originValue)+id+sheet;if(record->key.size()>4096)throw std::runtime_error("CSS key quota");}if(work.create)proposed.push_back(record);}
        if(!styleQuota(proposed))throw std::runtime_error("CSS registry quota");
        styleOperations.emplace(key,operation);JSGlobalContextRelease(parser);parser=nullptr;pumpStyles(page);
    }catch(...){
        if(parser)JSGlobalContextRelease(parser);postJson("FluentExtensions.ScriptResult","{\"operationId\":"+quote(operationId)+",\"id\":"+quote(id)+",\"pageId\":"+quote(pages.count(page)?pages.at(page):"")+",\"results\":[],\"error\":\"CSS operation unavailable or target changed\"}");
    }
}
