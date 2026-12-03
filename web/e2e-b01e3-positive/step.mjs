import { chromium } from 'playwright'
import assert from 'node:assert/strict'
import { writeFile } from 'node:fs/promises'

const step=JSON.parse(process.env.B01E3_STEP ?? '{}')
const token=process.env.B01E3_STEP_TOKEN
const receipt=process.env.B01E3_STEP_RECEIPT
if(!token || !receipt || !/^http:\/\/127\.0\.0\.1:\d+$/.test(step.origin) || !/^[a-f0-9]{32}$/.test(step.nonce)) throw Error('Invalid isolated input')
const claims=JSON.parse(Buffer.from(token.split('.')[1],'base64url').toString('utf8'))
assert.equal(claims.tenant_id,step.tenant)
const {stage,path,input}=step
const record={schema:'B01E3_BROWSER_STEP_V1',nonce:step.nonce,tenant:step.tenant,stage,path,origin:step.origin,
  sourceHeadSha:step.sourceHeadSha,workflowSha:step.workflowSha,runId:step.runId,attempt:step.attempt,
  actor:claims.actor_id,roles:claims.synthetic_role,completed:false,disposition:'NOT_EXECUTED'}
let browser
try{
  browser=await chromium.launch({headless:true})
  const context=await browser.newContext({baseURL:step.origin,serviceWorkers:'block'})
  const page=await context.newPage()
  page.setDefaultTimeout(12000)
  const health=await context.request.get('/health/live')
  const host=await health.json()
  assert.equal(host.verifierScope,'B01E_TEST_PROCESS_ONLY')
  assert.equal(host.nonce,step.nonce)
  record.apiPid=host.pid
  const button=(name,scope=page)=>scope.getByRole('button',{name,exact:true})
  const label=(name,scope=page)=>scope.getByLabel(name,{exact:true})
  const click=async(name,scope=page)=>button(name,scope).click()
  const fill=async(name,value,scope=page)=>label(name,scope).fill(String(value))
  const select=async(name,value,scope=page)=>label(name,scope).selectOption(String(value))
  const check=async(name,scope=page)=>scope.getByRole('checkbox',{name,exact:true}).check()
  const goto=async(route)=>{
    await page.goto(route)
    await label('Mã truy cập DEV').evaluate((element,value)=>{element.value=value},token)
    await click('Kết nối')
    await page.getByRole('navigation',{name:'Công việc DEV'}).waitFor()
    await page.getByText(step.tenant+' · '+claims.actor_id,{exact:true}).waitFor()
  }
  const observed=async(action,method='POST')=>{
    const responsePromise=page.waitForResponse(response=>new URL(response.url()).pathname===path &&
      response.request().method()===method,{timeout:15000})
    await action()
    const response=await responsePromise
    record.httpStatus=response.status()
    record.request=method==='POST'?response.request().postDataJSON():null
    record.response=await response.json()
    assert.equal(record.httpStatus,200)
    if(method==='POST'){
      // Compare business scope fields without substituting generated command identities.
      for(const key of ['tripId','customerId','selectionId','shipToSnapshotId','proposalId','proposalCommandId',
        'offerId','rightId','destinationTripId','confirmSourceId','bindingId','originRightId','expectedRevision',
        'manifestLineId','tripManifestLineId','shipToVersion','receivedCashAmount','verificationEvidenceRef','baseQuantity',
        'amount','counted','currency','outletId','confirmed','quantity','countedAmount','offeredAmount']){
        if(Object.hasOwn(input,key)){
          const actual=record.request[key]
          if(input[key]===null){assert.ok(actual===null||actual===undefined,key)}
          else if(typeof input[key]==='number')assert.equal(Number(actual),input[key],key)
          else assert.equal(actual,input[key],key)
        }
      }
    }
    record.ui=page.url().slice(step.origin.length)
  }
  if(stage==='browser-price-propose'){
    await goto('/work/commercial-b')
    await select('Khách hàng',input.customerId)
    await fill('Hiệu lực từ (UTC)',input.effectiveFromUtc)
    await fill('Hiệu lực đến (UTC, không bao gồm)',input.effectiveUntilUtc)
    await select('Chế độ thuế',input.taxMode)
    await fill('Chiết khấu cố định toàn đơn (VND)',input.orderDiscount)
    await fill('Số ngày thanh toán B (phải 0)',input.termsDays)
    await fill('Tín dụng B (VND, phải 0)',input.creditCap)
    await select('SKU 1',input.quotes[0].skuId)
    await fill('Đơn giá VND 1',input.quotes[0].unitPrice)
    await fill('Thuế suất 1',input.quotes[0].taxRate)
    await check('Tôi xác nhận nội dung đề xuất.')
    await observed(()=>click('Lưu đề xuất'))
  }else if(stage==='browser-price-approve'){
    await goto('/work/commercial-b')
    await select('Chọn đề xuất để xem chi tiết',input.proposalId)
    await check('Tôi đã đối chiếu toàn bộ đề xuất này.')
    await observed(()=>click('Phê duyệt chính sách'))
    assert.equal(record.request.proposalHash,input.proposalHash)
  }else if(stage==='witness-select'){
    await goto('/work/customers?customer='+input.customerId)
    await click('Nhập địa chỉ một lần')
    await select('Quốc gia',input.address.country)
    await select('Vùng DEV',input.address.region)
    await fill('Khu vực',input.address.locality)
    await fill('Địa chỉ giao',input.address.line)
    await fill('Người nhận',input.address.recipient)
    await observed(()=>click('Lưu lựa chọn'))
    assert.deepEqual(record.request.address,input.address)
  }else if(['witness-bind','witness-propose','witness-verify'].includes(stage)){
    await page.goto('/qualification/b01e3')
    await label('Mã truy cập DEV').evaluate((element,value)=>{element.value=value},token)
    const operation={'witness-bind':'address','witness-propose':'cash','witness-verify':'verify'}[stage]
    const title={address:'Chốt địa chỉ giao B',cash:'Đề nghị xác minh tiền B',verify:'Xác minh tiền B độc lập'}[operation]
    const form=page.locator('#'+operation)
    for(const field of await form.locator('input').all()){
      const name=await field.getAttribute('name')
      if(name==='counted'){await field.check();continue}
      await field.fill(String(input[name]??''))
    }
    await observed(()=>click(title,form))
    await form.locator('output[data-completed=true]').waitFor()
  }else if(stage==='sale'){
    await goto('/work/b-sale?trip='+input.tripId)
    await select('Dòng hàng B',input.tripManifestLineId)
    await select('Khách hàng',input.customerId)
    await select('ShipTo đã chốt',input.selectionId)
    await fill('Số lượng bán',input.baseQuantity)
    await select('Tiền mặt đã xác minh',input.verificationEvidenceRef)
    const preview=page.waitForResponse(r=>r.url().endsWith('/api/synthetic/app02d2/b01d/preview')&&r.request().method()==='POST')
    await click('Xem trước giao dịch')
    const quoted=await preview
    assert.equal(quoted.status(),200)
    await page.getByText('Phải trả 40.000 VND',{exact:true}).waitFor()
    await observed(()=>click('Ghi bán và giao'))
  }else if(['offer','accept','return','day2-unload'].includes(stage)){
    await goto('/work/settlement?trip='+input.tripId)
    if(stage==='offer'){
      await fill('Số tiền đề nghị nộp',input.offeredAmount)
      await observed(()=>click('Gửi đề nghị nộp tiền'))
    }else if(stage==='accept'){
      await fill('Số tiền kiểm đếm (VND)',input.countedAmount)
      await observed(()=>click('Xác nhận đã nhận tiền'))
    }else await observed(()=>click(stage==='return'?'Trả hàng tồn xe':'Bàn giao để đối soát'))
  }else if(/^(day2-)?accounting-(receive|post)$/.test(stage)){
    const delivery=path.split('/').at(-2)
    await goto('/work/finance?delivery='+delivery)
    const row=page.locator('li[data-delivery="'+delivery+'"]')
    await row.getByRole('button').click()
    await observed(()=>click(stage.endsWith('receive')?'Tiếp nhận nguồn':'Ghi sổ nguồn'))
  }else if(stage==='reconcile'||stage==='day2-reconcile'){
    await goto('/work/finance')
    await fill('Từ (gồm)',input.from)
    await fill('Cutoff (loại trừ)',input.cutoff)
    await fill('Đối soát tính đến',input.asOf)
    await observed(()=>click('Chạy đối soát'))
  }else if(stage==='assign-a'){
    const trip=path.split('/').at(-2)
    await goto('/work/trip-close?trip='+trip)
    const row=page.locator('[data-source-id="'+input.sourceId+'"]')
    await click('Giao việc',row)
    await select('Người phụ trách',input.assignee,row)
    const ict=new Date(Date.parse(input.dueAt)+7*3600000).toISOString().slice(0,16)
    await fill('Hạn xử lý (ICT)',ict,row)
    await fill('Hành động tiếp theo',input.nextAction,row)
    await fill('Lý do',input.reason,row)
    await observed(()=>click('Lưu giao việc',row))
  }else if(stage==='close'||stage==='day2-close'){
    await goto('/work/trip-close?trip='+path.split('/').at(-2))
    await click('Đóng chuyến')
    const dialog=page.getByRole('dialog',{name:'Xác nhận đóng chuyến'})
    await observed(()=>click('Xác nhận đóng chuyến',dialog))
  }else if(stage==='day2-bind'||stage==='day2-transfer'){
    const parts=path.split('/'), line=parts.at(-2), origin=parts.at(-4)
    await goto('/work/trip-close?trip='+origin)
    const row=page.locator('[data-source-id="'+line+'"]')
    if(stage==='day2-bind'){
      const form=row.getByRole('form',{name:'Xếp chuyến kế nhiệm'})
      await select('Chuyến đích',input.destinationTripId,form)
      await fill('Lượng xếp chuyến (EA)',input.quantity,form)
      await observed(()=>click('Xếp chuyến',form))
    }else{
      const form=row.getByRole('form',{name:'Chuyển HELD'})
      await select('Phần đã xếp',input.bindingId,form)
      await select('Quyền giữ gốc',input.originRightId,form)
      await fill('Lượng chuyển HELD (EA)',input.quantity,form)
      await observed(()=>click('Chuyển HELD',form))
    }
  }else if(stage==='day2-open-a'||stage==='day2-load-a'){
    await goto('/work/load?trip='+input.tripId)
    if(stage==='day2-open-a'){
      await check('Xác nhận xe không có tồn đầu SKU này')
      await observed(()=>click('Chuẩn bị tồn xe 0/0'))
    }else{
      await fill('Số lượng nạp dòng 1',input.lines[0].quantity)
      await observed(()=>click('Nạp hàng'))
      assert.equal(record.request.lines[0].rightId,input.lines[0].rightId)
    }
  }else if(stage==='day2-deliver-a'){
    await goto('/work/delivery?trip='+input.tripId)
    await fill('Số lượng đã giao dòng 1',input.quantity)
    await observed(()=>click('Xác nhận đã giao'))
  }else if(stage==='owner-report'||stage==='browser-restart-owner'){
    await observed(()=>goto('/work/owner'),'GET')
    await page.getByRole('heading',{name:'Tổng quan Chủ NPP',exact:true}).waitFor()
    assert.equal(record.response.tenantId,step.tenant)
  }else throw Error('Unrecognized fixed step')
  record.completed=true
  record.disposition='UI_HTTP_OBSERVED'
}catch(error){
  // Only redacted diagnostic text; never emit the token or request headers.
  record.disposition=String(error?.message??error).split(token).join('[redacted]').slice(0,900)
  process.exitCode=1
}finally{
  if(browser) await browser.close()
  await writeFile(receipt,JSON.stringify(record,null,2),{flag:'wx'})
}
