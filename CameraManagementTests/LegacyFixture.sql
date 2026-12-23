-- 전용 임시 서버에서만 기존 세 시험의 FK 기준 데이터를 준비한다.
-- 시험마다 무작위 스키마를 직접 만들므로 해당 cameras 테이블 생성 직후에 한 번만 삽입한다.
CREATE FUNCTION public.camera_test_fixture() RETURNS event_trigger LANGUAGE plpgsql AS $$
DECLARE obj record;
BEGIN
    FOR obj IN SELECT DISTINCT d.schema_name AS ns FROM pg_event_trigger_ddl_commands() d
        JOIN pg_class c ON c.oid=d.objid
        WHERE d.command_tag='CREATE TABLE' AND c.relname='cameras' AND d.schema_name ~ '^(test|auto|shutdown)_[0-9a-f]{32}$'
    LOOP
        EXECUTE format('INSERT INTO %I.camera_groups(name) VALUES ($1)', obj.ns) USING '건물 A';
        EXECUTE format('INSERT INTO %I.cameras(camera_id, name, group_id, rtsp_url)
            SELECT $1, $2, id, $3 FROM %I.camera_groups WHERE name=$4', obj.ns, obj.ns)
            USING 'CAM-01', '시험', 'rtsp://127.0.0.1/test', '건물 A';
    END LOOP;
END $$;
CREATE EVENT TRIGGER camera_fixture ON ddl_command_end WHEN TAG IN ('CREATE TABLE')
    EXECUTE FUNCTION public.camera_test_fixture();
