// Private-root getViews projection. JSON carries an authoritative inventory,
// never a Window substitute: only actual same-VM globals leave this callback.
struct ViewDocumentSnapshot {
    std::string id,documentId,role,epoch,pageId,frameId,nativeIdentity;
    Ref page=nullptr,frame=nullptr,world=nullptr;
    Mutable context=nullptr,request=nullptr,views=nullptr;
};
static ViewDocumentSnapshot copyViewDocument(const Document& doc) {
    return {doc.id,doc.documentId,doc.role,doc.epoch,doc.pageId,doc.frameId,doc.nativeIdentity,doc.page,doc.frame,doc.world,doc.context,doc.request,doc.views};
}
static Document* locateViewDocument(const ViewDocumentSnapshot& expected,bool caller=false) {
        auto found=functions.find(caller?expected.views:expected.request);
        if(found==functions.end())throw std::runtime_error("The extension view was retired");auto doc=found->second;
        if(doc->documentId!=expected.documentId || doc->id!=expected.id || doc->role!=expected.role || doc->epoch!=expected.epoch || doc->page!=expected.page || doc->frame!=expected.frame
            || doc->world!=expected.world || doc->context!=expected.context || doc->request!=expected.request || doc->views!=expected.views || !doc->mainFrame || doc->role=="content"
            || doc->pageId!=expected.pageId || doc->frameId!=expected.frameId || doc->nativeIdentity!=expected.nativeIdentity)throw std::runtime_error("The extension view changed");return doc;
}
static Document* currentViewDocument(const ViewDocumentSnapshot& expected,Ref context,bool caller=false) {
    auto doc=locateViewDocument(expected,caller);if(context!=expected.context || !authorized(*doc,context))throw std::runtime_error("Extension view authority was revoked");
    doc=locateViewDocument(expected,caller);if(!WKBundleFrameIsMainFrame(expected.frame))throw std::runtime_error("A private root view is required");return locateViewDocument(expected,caller);
}
// Calls the document's own native bridge directly. Page or extension script can
// replace or intercept a global name, so native code never looks one up.
static std::string privateHostCall(Ref context,Mutable request,const char* method,const std::string& args) {
    auto methodString=JSStringCreateWithUTF8CString(method),argumentString=JSStringCreateWithUTF8CString(args.c_str());
    const Ref arguments[]={JSValueMakeString(context,methodString),JSValueMakeString(context,argumentString)};
    JSStringRelease(methodString);JSStringRelease(argumentString);Ref error=nullptr;
    auto value=bridge(context,request,nullptr,2,arguments,&error);
    if(error || !value || JSValueGetType(context,value)!=4)throw std::runtime_error("The private extension host call failed");return valueText(context,value);
}
static Mutable viewHostResult(CreationParser& parser) {
    auto ok=property(parser.context,parser.root,"ok");if(JSValueGetType(parser.context,ok)!=2 || !JSValueToBoolean(parser.context,ok))throw std::runtime_error("Private view inventory was rejected");
    return object(parser.context,property(parser.context,parser.root,"result"));
}
static void registerPrivateViewRoot(Ref context,Mutable request) {
    CreationParser parser(privateHostCall(context,request,"extension.registerView","{}"));auto result=viewHostResult(parser);
    auto registered=property(parser.context,result,"registered");if(JSValueGetType(parser.context,registered)!=2 || !JSValueToBoolean(parser.context,registered))throw std::runtime_error("Private root registration failed");
}
static std::string getViewsFilter(Ref context,size_t count,const Ref arguments[]) {
    if(count>1)throw std::runtime_error("Expected at most one getViews filter");
    if(!count || JSValueGetType(context,arguments[0])==0 || JSValueGetType(context,arguments[0])==1)return "{}";
    if(JSValueGetType(context,arguments[0])!=5)throw std::runtime_error("Expected a getViews filter object");
    auto input=object(context,arguments[0]);
    struct Names {Ref value;~Names(){if(value)JSPropertyNameArrayRelease(value);}} names{JSObjectCopyPropertyNames(context,input)};
    if(!names.value || JSPropertyNameArrayGetCount(names.value)>3)throw std::runtime_error("Too many view filters");
    for(size_t index=0;index<JSPropertyNameArrayGetCount(names.value);index++){
        const auto name=jsText(JSPropertyNameArrayGetNameAtIndex(names.value,index));
        if(name!="type" && name!="windowId" && name!="tabId")throw std::runtime_error("Unknown getViews filter");
    }
    // Known filters can be inherited or non-enumerable. Do not silently ignore
    // one merely because property-name enumeration omitted it.
    for(auto name:{"windowId","tabId"}){auto value=property(context,input,name);if(JSValueGetType(context,value)!=0)throw std::runtime_error("Tab and window view filters are not implemented for every private view");}
    auto type=property(context,input,"type");
    if(JSValueGetType(context,type)==0)return "{}";
    if(JSValueGetType(context,type)!=4)throw std::runtime_error("View type must be a string");
    auto text=valueText(context,type);if(text!="popup" && text!="tab" && text!="sidebar")throw std::runtime_error("Unknown view type");return "{\"type\":"+quote(text)+"}";
}
struct ViewReferences {
    Ref caller;std::vector<Mutable> contexts;std::vector<Ref> windows,frames,pages;
    explicit ViewReferences(Ref context):caller(context){}
    ~ViewReferences(){for(auto value:windows)JSValueUnprotect(caller,value);for(auto value:contexts)JSGlobalContextRelease(value);for(auto value:frames)WKRelease(value);for(auto value:pages)WKRelease(value);}
    void retain(const ViewDocumentSnapshot& doc){pages.push_back(WKRetain(doc.page));frames.push_back(WKRetain(doc.frame));}
    void append(Mutable context,Ref window){contexts.push_back(JSGlobalContextRetain(context));JSValueProtect(caller,window);windows.push_back(window);}
};
static std::string viewField(Ref context,Mutable row,const char* name,size_t maximum=256) {
    auto value=property(context,row,name);if(JSValueGetType(context,value)!=4)throw std::runtime_error("Invalid native view metadata");
    auto text=valueText(context,value);if(text.empty() || text.size()>maximum || text.find('\0')!=std::string::npos)throw std::runtime_error("Invalid native view identity");return text;
}
static Ref getPrivateViews(Ref context,Mutable function,Mutable,size_t count,const Ref arguments[],Ref* exception) {
    try {
        Ref result=nullptr;
        {
            auto found=functions.find(function);if(found==functions.end() || found->second->views!=function)throw std::runtime_error("The extension view getter was retired");
            const auto caller=copyViewDocument(*found->second);ViewReferences references(context);references.retain(caller);
            currentViewDocument(caller,context,true);
            // Enumerating/coercing extension-owned filter properties can run
            // script. Only copied authority crosses that reentry boundary.
            const auto filter=getViewsFilter(context,count,arguments);currentViewDocument(caller,context,true);
            CreationParser inventory(privateHostCall(context,caller.request,"extension.getViewsInventory",filter));currentViewDocument(caller,context,true);
            auto data=viewHostResult(inventory);const auto stamp=viewField(inventory.context,data,"stamp",64);
            auto entries=object(inventory.context,property(inventory.context,data,"views"));const auto total=length(inventory.context,entries,128);
            std::vector<ViewDocumentSnapshot> selected;std::unordered_set<std::string> seen;
            for(unsigned index=0;index<total;index++){
                auto row=object(inventory.context,JSObjectGetPropertyAtIndex(inventory.context,entries,index,nullptr));
                if(viewField(inventory.context,row,"processId",20)!=std::to_string(GetCurrentProcessId()))throw std::runtime_error("A selected view is in another renderer");
                const auto documentId=viewField(inventory.context,row,"documentId",128),nativeKey=viewField(inventory.context,row,"nativeKey",2048);
                if(!seen.insert(documentId).second)throw std::runtime_error("Duplicate selected private view");
                const auto pageId=viewField(inventory.context,row,"pageId",128),frameId=viewField(inventory.context,row,"frameId",128),epoch=viewField(inventory.context,row,"epoch",128),role=viewField(inventory.context,row,"role",16);
                ViewDocumentSnapshot target;bool located=false;
                for(const auto& value:documents)if(value->id==caller.id && value->documentId==documentId && value->mainFrame && value->role==role && value->epoch==epoch
                    && value->pageId==pageId && value->frameId==frameId && value->nativeIdentity==nativeKey){if(located)throw std::runtime_error("Ambiguous private view");target=copyViewDocument(*value);located=true;}
                if(!located)throw std::runtime_error("A selected view has no current local Document");
                references.retain(target);currentViewDocument(target,target.context);
                auto targetContext=WKBundleFrameGetJavaScriptContextForWorld(target.frame,WKBundleScriptWorldNormalWorld());
                currentViewDocument(caller,context,true);currentViewDocument(target,target.context);
                if(!targetContext || targetContext!=target.context || JSContextGetGroup(targetContext)!=JSContextGetGroup(context))throw std::runtime_error("A selected view uses another JavaScript VM");
                auto window=JSContextGetGlobalObject(targetContext);if(!window)throw std::runtime_error("The selected native Window is unavailable");
                references.append(targetContext,window);selected.push_back(std::move(target));
            }
            CreationParser repeated(privateHostCall(context,caller.request,"extension.getViewsInventory",filter));
            if(viewField(repeated.context,viewHostResult(repeated),"stamp",64)!=stamp)throw std::runtime_error("The private view inventory changed");
            currentViewDocument(caller,context,true);for(const auto& target:selected)currentViewDocument(target,target.context);
            // A later target authorization can reenter and retire an earlier
            // one. Finish with a data-only relookup of every copied identity.
            locateViewDocument(caller,true);for(const auto& target:selected)locateViewDocument(target);
            Ref error=nullptr;result=JSObjectMakeArray(context,references.windows.size(),references.windows.empty()?nullptr:references.windows.data(),&error);
            if(error || !result)throw std::runtime_error("Native Window array creation failed");
            // Protect the result while temporary context/frame leases and
            // private parser VMs are released. There is no long-lived cache.
            JSValueProtect(context,result);
        }
        JSValueUnprotect(context,result);return result;
    }catch(const std::exception& error){
        auto message=JSStringCreateWithUTF8CString(error.what());const Ref errorArguments[]={JSValueMakeString(context,message)};JSStringRelease(message);Ref creationError=nullptr;
        auto value=JSObjectMakeError(context,1,errorArguments,&creationError);if(exception)*exception=creationError?creationError:value;return nullptr;
    }catch(...){
        auto message=JSStringCreateWithUTF8CString("Extension views could not be read");if(exception)*exception=JSValueMakeString(context,message);JSStringRelease(message);return nullptr;
    }
}
